using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Search;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// <c>web_search</c>: sends the model's words to the search service an admin chose for the org (<see cref="SearchSetting"/>), and
/// returns the hits as <c>"1. {title}\n{address}\n{extract}"</c>, a blank line between each. It only reads: no card, and a
/// redelivered call is simply run again. Its results come from outside (<see cref="ToolDefinition.BringsOutsideContent"/>), and
/// each hit's address line is an address the turn has seen (<see cref="ToolDefinition.ProvidesAddresses"/>): the only one in it,
/// since <see cref="SearchHits.Shape"/> leaves the title and extract no scheme. The words searched for are never in the result.
/// What it returns may be seen by the room, as a fetched page may.
/// <para>
/// The words leave the install, so a query that carries a key (<see cref="KeyShapes.Carries"/>: anything shaped like one, or
/// any secret one of <paramref name="secrets"/> holds) is never sent, nor one that can't be shown not to. That is checked when
/// approval is asked and again when the call runs. A request carries the words, the count and the service's own headers
/// (<see cref="ISearchProvider"/>), and nothing about who asked: the adapter is given nothing else. The query and the key are
/// never logged, and nothing a service sent with a failure is passed on.
/// </para>
/// <para>
/// A service that hasn't answered within <see cref="AnswerWithin"/> on <paramref name="time"/> is down; the caller's own cancel
/// stays a cancel. Every other failure is a failed result in a fixed sentence: it never throws for one.
/// </para>
/// </summary>
public sealed class WebSearchTool(IEnumerable<ISearchProvider> providers, ISearchTransport transport, IEnumerable<IKnownSecrets> secrets,
    ISecretProtector protector, TimeProvider? time = null) : ITool
{
    public const string Name = SearchSetting.ToolName;

    /// <summary>The longest query that is sent, in characters.</summary>
    public const int MaxQueryChars = 400;

    /// <summary>The longest result; a hit that would take it past this is left off, with every hit after it.</summary>
    public const int MaxResultChars = 8_000;

    public const int DefaultCount = 5;
    public const int MaxCount = 10;

    /// <summary>How long a service has to answer before it is taken to be down.</summary>
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(15);

    private const string Description =
        "Searches the web and returns up to 10 results, each with a title, an address and a short extract. " +
        "Use it to find pages, then read one with web_fetch. The search words are sent to a search service, so put no private details in them.";

    private const string Schema =
        """{"type":"object","properties":{"query":{"type":"string","description":"The words to search for."},"count":{"type":"integer","minimum":1,"maximum":10,"description":"How many results, 1 to 10 (5 if not given)."}},"required":["query"]}""";

    private const string NoResults = "No results for this search.";
    private const string NoQuery = "web_search needs a query: the words to search for.";
    private const string TooLong = "web_search won't send a search over 400 characters.";
    private const string CarriesAKey = "web_search won't send a search that carries something shaped like a key or token.";
    private const string CantCheck = "web_search couldn't check the search for keys, so it didn't send it.";
    private const string NotSetUp = "Web search isn't set up on this server. An admin can set it up on the Providers page.";
    private const string KeyUnreadable = "The search service's key can't be read. An admin needs to enter it again on the Providers page.";

    private static string Sentence(SearchFault fault) => fault switch
    {
        SearchFault.KeyRefused => "The search service refused this server's key. An admin needs to check it on the Providers page.",
        SearchFault.Limit => "The search service's limit has been reached for now. Try again later, or answer without searching.",
        SearchFault.Down => "The search service didn't answer. Try again in a moment, or answer without searching.",
        SearchFault.FormatOff => "The SearXNG server refused to answer in JSON. Its settings need the json format turned on.",
        _ => "The search service sent an answer web_search couldn't read.",
    };

    public ToolDefinition Definition { get; } = new(
        Name,
        Description,
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(20),
        // A hit's address comes from the service's index: an address on a result's address line is one the turn has seen.
        ProvidesAddresses: true,
        // And so does every word of a result: a turn whose search succeeded has read outside content. A failure is one of the fixed
        // sentences above, and read nothing.
        BringsOutsideContent: true);

    /// <summary>Null, or a failing need: a search asks nobody, and one that won't do is declined before anything is sent.</summary>
    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        await RefusalAsync(Read(call.ArgumentsJson).Query, ct) is { } refusal ? ApprovalNeed.Fails(refusal) : null;

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var room = Visibility.Of(Scope.Room(ctx.Room));
        var (query, count) = Read(call.ArgumentsJson);
        // Again here: a call that reaches this without the approval check still sends nothing it shouldn't.
        if (await RefusalAsync(query, ct) is { } refusal) return ToolResult.Fail(refusal, room);

        // Idiom deviation: the setting is loaded by hand, and the logger taken from the call's scope, where a Wolverine chain would
        // take an [Entity] and an injected ILogger. A tool is an ITool run by ExecuteToolHandler, not a chain of its own: it is a
        // singleton that keeps no scoped service, and is handed the message's scope for each call, as the list and job tools are.
        SearchSetting? setting;
        await using (var q = services.GetRequiredService<IDocumentStore>().QuerySession())
            setting = await q.LoadAsync<SearchSetting>(ctx.Org.Value, ct);
        // Turned off, or a kind no adapter serves: either way there is nowhere to send it.
        if (setting is null || providers.FirstOrDefault(p => p.Kind == setting.Kind) is not { } provider)
            return ToolResult.Fail(NotSetUp, room);

        string? key = null;
        if (setting.Kind == SearchSetting.Brave
            && (setting.ProtectedKey is not { } protectedKey || !protector.TryUnprotect(protectedKey, out key) || string.IsNullOrEmpty(key)))
            return ToolResult.Fail(KeyUnreadable, room);

        var logger = services.GetRequiredService<ILogger<WebSearchTool>>();
        var answer = await SearchAsync(provider, query!, count, new SearchAccess(setting.Url, key), ct);
        if (answer.Fault is { } fault)
        {
            // The call, the service and what went wrong: never the words, the key or anything the service sent.
            logger.LogInformation("web_search call {CallId} to {Kind} failed: {Fault}", call.CallId, setting.Kind, fault);
            return ToolResult.Fail(Sentence(fault), room);
        }

        var hits = SearchHits.Shape(answer.Hits, query!, count);
        var (text, shown) = Format(hits);
        logger.LogInformation("web_search call {CallId} to {Kind}: {Hits} results", call.CallId, setting.Kind, shown);
        return ToolResult.Ok(text, room);
    }

    /// <summary>
    /// The search, under <see cref="AnswerWithin"/>. The adapter rethrows a cancel of the token it was given, so a search that ran
    /// out of time is mapped to <see cref="SearchFault.Down"/> here; the caller's own cancel goes on up.
    /// </summary>
    private async Task<SearchAnswer> SearchAsync(ISearchProvider provider, string query, int count, SearchAccess access, CancellationToken ct)
    {
        using var stalled = new CancellationTokenSource(AnswerWithin, time ?? TimeProvider.System);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, stalled.Token);
        try
        {
            return await provider.SearchAsync(query, count, access, transport.Create(), either.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stalled.IsCancellationRequested)
        {
            return SearchAnswer.Failed(SearchFault.Down);
        }
    }

    /// <summary>
    /// Why <paramref name="query"/> won't be sent, or null: none at all; over <see cref="MaxQueryChars"/>; carrying a key; or held
    /// secrets that can't be listed, so that it can't be shown not to. Never the query, nor what in it matched.
    /// </summary>
    private async Task<string?> RefusalAsync(string? query, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(query)) return NoQuery;
        if (query.Length > MaxQueryChars) return TooLong;
        var known = new List<string>();
        try
        {
            foreach (var source in secrets) known.AddRange(await source.ListAsync(ct));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return CantCheck;
        }
        return KeyShapes.Carries(query, known) ? CarriesAKey : null;
    }

    /// <summary>
    /// The hits, numbered, a blank line between each. A hit is added only while it still fits in <see cref="MaxResultChars"/>,
    /// so the result is never cut. The query is not in it. Also how many hits it holds.
    /// </summary>
    private static (string Text, int Shown) Format(IReadOnlyList<SearchHit> hits)
    {
        if (hits.Count == 0) return (NoResults, 0);
        var text = new StringBuilder();
        var shown = 0;
        foreach (var hit in hits)
        {
            var block = $"{shown + 1}. {hit.Title}\n{hit.Url}\n{hit.Snippet}";
            var separator = shown == 0 ? "" : "\n\n";
            if (text.Length + separator.Length + block.Length > MaxResultChars) break;
            text.Append(separator).Append(block);
            shown++;
        }
        return (text.ToString(), shown);
    }

    /// <summary>
    /// The query (trimmed; null when there is no string <c>query</c>) and the count: 1 to <see cref="MaxCount"/>, and
    /// <see cref="DefaultCount"/> when it is missing or not a number.
    /// </summary>
    private static (string? Query, int Count) Read(string argumentsJson)
    {
        try
        {
            using var args = JsonDocument.Parse(argumentsJson);
            var root = args.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, DefaultCount);
            var query = root.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString()?.Trim() : null;
            var count = root.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDouble(out var n)
                ? (int)Math.Clamp(Math.Round(n), 1, MaxCount)
                : DefaultCount;
            return (query, count);
        }
        catch (JsonException)
        {
            return (null, DefaultCount);
        }
    }
}
