using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Meshstead.Jobs;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools;

/// <summary>Settings for <c>web_fetch</c>, from <c>Meshstead:Tools:WebFetch</c>.</summary>
public sealed class WebFetchOptions
{
    public const string Section = "Meshstead:Tools:WebFetch";

    /// <summary>
    /// Hosts an admin chose to let <c>web_fetch</c> reach even though they are on the LAN. Matched exactly, ignoring
    /// case: no wildcards, and a subdomain of an allowed host is not allowed.
    /// </summary>
    public string[] AllowHosts { get; set; } = [];
}

/// <summary>Gives <c>web_fetch</c> the invoker it sends requests through. Tests replace it.</summary>
public interface IWebFetchTransport
{
    HttpMessageInvoker Create();
}

/// <summary>
/// The production transport: one shared invoker over <see cref="WebFetchTool.CreateHandler"/>, guarded by a
/// <see cref="GuardedConnector"/> that looks names up with <see cref="IHostResolver"/>, holds every address to the
/// host's <see cref="GuardFloor"/>, and dials real sockets.
/// </summary>
public sealed class WebFetchTransport : IWebFetchTransport, IDisposable
{
    private readonly Lazy<SocketsHttpHandler> _handler;
    private readonly Lazy<HttpMessageInvoker> _invoker;

    public WebFetchTransport(IHostResolver resolver, IOptions<WebFetchOptions> options, GuardFloor floor)
    {
        var allow = new HashSet<string>(options.Value.AllowHosts ?? []);
        _handler = new(() => WebFetchTool.CreateHandler(new GuardedConnector(resolver, allow, GuardedConnector.DialAsync, floor)));
        _invoker = new(() => new HttpMessageInvoker(_handler.Value, disposeHandler: true));
    }

    /// <summary>The handler every request goes through, as built (exposed so that tests can check how).</summary>
    public SocketsHttpHandler Handler => _handler.Value;

    public HttpMessageInvoker Create() => _invoker.Value;

    public void Dispose()
    {
        if (_invoker.IsValueCreated) _invoker.Value.Dispose();
        else if (_handler.IsValueCreated) _handler.Value.Dispose();
    }
}

/// <summary>
/// Whose fault a failed fetch is. <see cref="Own"/>: the address, or what is at it, can't be fetched as asked (a 4xx, a
/// redirect loop, a refused address, a key in the address, content that isn't text); asking again changes nothing.
/// <see cref="SourceDown"/>: the site could not be reached or did not answer well (a connection failure, a timeout, a
/// 5xx); it may be fine on the next try.
/// </summary>
public enum FetchFault { Own, SourceDown }

/// <summary>
/// What <see cref="WebFetchTool.FetchAsync"/> found: <paramref name="Text"/> for a page that loaded (and then no fault and
/// no error), or <paramref name="Fault"/> with <paramref name="Error"/>, the words that name the host and nothing it
/// resolved to.
/// </summary>
public sealed record FetchAnswer(string? Text, FetchFault? Fault, string? Error)
{
    public static FetchAnswer Page(string text) => new(text, null, null);
    public static FetchAnswer Failed(FetchFault fault, string error) => new(null, fault, error);
}

/// <summary>
/// <c>web_fetch</c>: reads one web page and gives its text. Only http and https; only public addresses (see
/// <see cref="GuardedConnector"/>), checked again for every redirect, of which it follows at most five; at most
/// 2 MB is read. HTML is reduced to text by <see cref="HtmlText.From"/>; other text is given as it is, and anything
/// else is refused. What it read may be seen by the room. It never throws: a refusal or a failure is a failed
/// result that names the host it was asked for, never an address it resolved to.
/// <para>
/// An address that carries a key (<see cref="KeyShapes.Carries"/>: anything shaped like one, or any secret one of
/// <paramref name="secrets"/> holds) is never fetched, so a model can't send a key out in an address. That is checked
/// when approval is asked, again when the call runs, and for every redirect before it is followed. The refusal is
/// always <see cref="CarriesAKey"/>: never the address, nor what in it matched.
/// </para>
/// <para>
/// In a shared room, an address the agent composed itself waits for the asker (Task 17); in the speaker's own private chat,
/// and so in their own jobs' runs, it does not (<see cref="IsOwnersOwnPlace"/>). The address is read with
/// <see cref="UrlText.Normalize"/>, the agent module's own normalizer, and it is that string which is compared and that
/// string which is fetched. In a shared room it runs without asking only when it is in the call's
/// <see cref="ToolCallScope.SeenUrls"/>: the addresses the turn saw in a person's message or in a page or search result. An
/// address over <see cref="UrlText.MaxLength"/> characters fails before any card, everywhere.
/// </para>
/// </summary>
public sealed class WebFetchTool(IWebFetchTransport transport, IEnumerable<IKnownSecrets> secrets, TimeProvider? time = null) : ITool
{
    public const string Name = "web_fetch";

    /// <summary>The most bytes of a page that are read.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>The most redirects followed for one call.</summary>
    public const int MaxRedirects = 5;

    /// <summary>Put before a page's text when the page was longer than <see cref="MaxBytes"/>.</summary>
    public const string CutNotice = "[Only the first 2 MB of this page was read.]\n";

    /// <summary>
    /// The longest one request waits for the site to start answering (its response headers). A site that accepted the
    /// connection and says nothing for this long is told as that, not as a stall of the whole call. Once it has answered,
    /// its body may use what is left of <see cref="ToolDefinition.Timeout"/>.
    /// </summary>
    public static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(15);

    /// <summary>The most links of one page that go in the result.</summary>
    public const int MaxLinks = 100;

    /// <summary>The most characters the result's links block is; it is cut at a line end, before the text.</summary>
    public const int MaxLinksChars = 6_000;

    private const string NeedsUrl = "web_fetch needs a full web address, starting with http:// or https://.";
    private const string OnlyHttp = "web_fetch only fetches http and https addresses.";
    /// <summary>The only answer to an address that carries a key.</summary>
    public const string CarriesAKey = "web_fetch won't fetch an address that carries something shaped like a key or token.";
    private const string CantCheck = "web_fetch couldn't check the address, so it didn't fetch it.";
    /// <summary>The answer to an address longer than <see cref="UrlText.MaxLength"/> characters.</summary>
    public const string TooLong = "web_fetch won't fetch an address over 2,048 characters.";

    /// <summary>The reason an address the agent composed is put to the asker, before the whole address.</summary>
    public const string ComposedReason =
        "The agent wrote this address itself; it did not come from you or from a page it read. Fetching it sends the whole address to that site: ";

    /// <summary>What "allow for this turn" covers on a composed address: every composed address in the turn.</summary>
    public const string ComposedTurnKey = "composed-urls";

    /// <summary>What the card says "allow for this turn" covers on a composed address.</summary>
    public const string ComposedTurnLabel = "Fetch any address the agent writes itself, for the rest of this reply";

    /// <summary>What a standing rule for composed addresses on one host is keyed by, before the host (<see cref="ApprovalNeededAsync"/>).</summary>
    public const string ComposedHostKeyPrefix = "composed-urls:host:";

    /// <summary>
    /// The answer to a redirect off the host a call was always allowed for: a rule for one site never reaches another through
    /// that site's redirects (an open redirector would make it reach every site).
    /// </summary>
    public static string RedirectedOffHost(string host) => $"The page redirected to another site ({host}). Ask again to follow it.";

    private const string RedirectScheme = "The page redirected to an address that isn't http or https, so web_fetch didn't follow it.";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Reads a public web page and returns its text (HTML is reduced to plain text; at most 2 MB is read). " +
        "Give a full http:// or https:// address. Addresses on the local network are refused.",
        """{"type":"object","properties":{"url":{"type":"string","description":"The full address of the page, starting with http:// or https://."}},"required":["url"]}""",
        ToolEffect.Read,
        TimeSpan.FromSeconds(30),
        // A page's addresses come from outside: an address in what it read is one the turn has seen.
        ProvidesAddresses: true,
        // And so does its text: a turn that has read a page saves no skill (skills plan, Ruling 25).
        BringsOutsideContent: true, Group: ToolGroups.Web);

    /// <summary>
    /// The handler every request goes through. It never uses a proxy (with one, the guard would be asked to vet the
    /// proxy's address and not the page's), follows no redirects itself (the tool does, checking each one), keeps no
    /// cookies (it is shared by everyone), and opens every connection through <paramref name="connector"/>.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(GuardedConnector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        return new SocketsHttpHandler
        {
            UseProxy = false,
            Proxy = null,
            AllowAutoRedirect = false,
            UseCookies = false,
            PreAuthenticate = false,
            Credentials = null,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            // A page cut off at the limit is closed, not read to its end.
            MaxResponseDrainSize = 0,
            ConnectCallback = (c, ct) => connector.ConnectAsync(c.DnsEndPoint.Host, c.DnsEndPoint.Port, ct),
        };
    }

    /// <summary>
    /// The key check comes first, and fails the call outright: nobody is asked to approve sending a key out. So a card's
    /// reason, which quotes the whole address, never quotes a key. Then an address that is too long fails. Then, in the
    /// owner's own place (<see cref="IsOwnersOwnPlace"/>), any other address runs without asking. Elsewhere an address the
    /// turn did not see (<see cref="ToolCallScope.SeenUrls"/>) is put to the asker alone: it is theirs to send, so only they
    /// approve it (an admin may only deny). The address is never cut: what would be sent sits in its query.
    /// </summary>
    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (ReadRawUrl(call.ArgumentsJson) is not { } raw) return null;
        var need = await KeyNeedAsync(raw, ct);
        if (need is not null) return need;
        if (IsTooLong(raw)) return ApprovalNeed.Fails(TooLong);
        // Not an http address at all: InvokeAsync fails it in its own words, and nothing is sent.
        if (UrlText.Normalize(raw) is not { } url) return null;
        if (IsOwnersOwnPlace(ctx)) return null;
        if (services.GetService<ToolCallScope>()?.SeenUrls is { } seen && seen.Contains(url, StringComparer.Ordinal)) return null;

        var host = new Uri(url).IdnHost.ToLowerInvariant();
        return new ApprovalNeed(ComposedReason + url, Scope.Person(ctx.Speaker))
        {
            TurnKey = ComposedTurnKey,
            TurnLabel = ComposedTurnLabel,
            StandingKey = ComposedHostKeyPrefix + host,
            StandingLabel = $"Fetch addresses the agent writes itself on {host}",
        };
    }

    /// <summary>
    /// Whether a composed address runs without a card: the turn is in its speaker's own private chat with this agent, heard by them
    /// alone (<see cref="JobTools.InPrivateChat"/>), which is also the only place their own jobs run (authority design §3.4, "private
    /// chats stay on the owner's dial"). A private chat is not only the owner's own words: it can read content from every room the
    /// speaker can see (<c>list_read</c> shows a shared room's list, with items other members added, and asks nothing). So in the
    /// private chat the cut relies on the key and held-secret refusals, the length cap and the address guard alone; nothing stops
    /// other ordinary text the turn has read from leaving in an address. Every other room keeps the card. The key check, the length
    /// check, the address guard and the outside mark are the same here as anywhere. Authority slice 2 (Task 1b) re-bounds this: the
    /// card comes back once the turn has read room-scoped content.
    /// </summary>
    internal static bool IsOwnersOwnPlace(TurnContext ctx) => JobTools.InPrivateChat(ctx);

    /// <summary>Task 15's check: a failing need when <paramref name="raw"/> carries a key, or can't be shown not to.</summary>
    private async Task<ApprovalNeed?> KeyNeedAsync(string raw, CancellationToken ct)
    {
        IReadOnlyList<string> known;
        try
        {
            known = await KnownSecretsAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Without the list, nothing can be shown not to carry a key: the call fails, and nobody is asked.
            return ApprovalNeed.Fails(CantCheck);
        }
        return KeyShapes.Carries(raw, known) ? ApprovalNeed.Fails(CarriesAKey) : null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var room = Visibility.Of(Scope.Room(ctx.Room));
        var raw = ReadRawUrl(call.ArgumentsJson);
        if (Unfetchable(raw) is { } unfetchable) return ToolResult.Fail(unfetchable, room);

        IReadOnlyList<string> known;
        try
        {
            known = await KnownSecretsAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Without the list, nothing can be shown not to carry a key, so nothing is fetched.
            return ToolResult.Fail(CantCheck, room);
        }

        // Approved under a host's standing key (always allowed, or by its rule): the call stays on that host.
        var approvedKey = services.GetService<ToolCallScope>()?.ApprovedKey;
        var onlyHost = approvedKey is not null && approvedKey.StartsWith(ComposedHostKeyPrefix, StringComparison.Ordinal)
            ? approvedKey[ComposedHostKeyPrefix.Length..]
            : null;
        var answer = await FetchCoreAsync(raw!, known, onlyHost, ct);
        // A failure here can carry what the site sent (the type of its answer, the host it redirected to): from outside, as a page is.
        return answer.Error is { } error ? ToolResult.Fail(error, room) with { FromOutside = true } : ToolResult.Ok(answer.Text!, room);
    }

    /// <summary>
    /// Fetches one page: the same transport, redirect guard, key checks and 2 MB cap as <c>web_fetch</c>, with no turn
    /// around it. <paramref name="known"/> is every secret the caller's sources hold (<see cref="KeyShapes.Carries"/>).
    /// It never throws for a refusal or a failure (see <see cref="FetchAnswer"/>); it throws only when
    /// <paramref name="ct"/> is cancelled. Having no tool runner around it, it bounds itself: a site that has not finished
    /// answering within the tool's own time (<see cref="ToolDefinition.Timeout"/>, 30 s) is <see cref="FetchFault.SourceDown"/>,
    /// where the caller's own cancel is still a cancel. <paramref name="landedOn"/>, when given, is told the host (lower-case) of the address the
    /// page was finally read from, after any redirects (a job's check names it when it is not the approved address's host).
    /// </summary>
    public async Task<FetchAnswer> FetchAsync(string url, IReadOnlyList<string> known, CancellationToken ct, Action<string>? landedOn = null)
    {
        using var stalled = new CancellationTokenSource(Definition.Timeout, time ?? TimeProvider.System);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, stalled.Token);
        try
        {
            return await FetchCoreAsync(url, known, onlyHost: null, either.Token, landedOn);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stalled.IsCancellationRequested)
        {
            var host = ToUri(url)?.Host ?? "The site";
            return FetchAnswer.Failed(FetchFault.SourceDown, $"{host} didn't answer within {(int)Definition.Timeout.TotalSeconds} seconds.");
        }
    }

    private async Task<FetchAnswer> FetchCoreAsync(string raw, IReadOnlyList<string> known, string? onlyHost, CancellationToken ct,
        Action<string>? landedOn = null)
    {
        if (Unfetchable(raw) is { } unfetchable) return FetchAnswer.Failed(FetchFault.Own, unfetchable);
        if (KeyShapes.Carries(raw, known)) return FetchAnswer.Failed(FetchFault.Own, CarriesAKey);
        if (IsTooLong(raw)) return FetchAnswer.Failed(FetchFault.Own, TooLong);
        // The string compared with the turn's seen addresses is the string fetched: never the model's own spelling.
        if (UrlText.Normalize(raw) is not { } normalized) return FetchAnswer.Failed(FetchFault.Own, NeedsUrl);
        var url = new Uri(normalized);

        var first = url.Host;
        var redirects = 0;
        try
        {
            var invoker = transport.Create();
            while (true)
            {
                // HTTP/1.1 or lower, never 2 or 3 by upgrade: HTTP/3 runs over QUIC (UDP), and its connections are not
                // opened through ConnectCallback, so they would bypass the guard.
                using var request = new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };
                request.Headers.UserAgent.ParseAdd("Meshstead-web_fetch/1.0");
                request.Headers.Accept.ParseAdd("text/html, text/plain;q=0.9, */*;q=0.1");

                using var response = await SendAsync(invoker, request, ct);

                if (IsRedirect(response.StatusCode))
                {
                    if (redirects == MaxRedirects)
                        return FetchAnswer.Failed(FetchFault.Own, $"The page at {first} redirected more than {MaxRedirects} times, so web_fetch stopped.");
                    if (NextUrl(url, response) is not { } hop)
                        return FetchAnswer.Failed(FetchFault.Own, $"{url.Host} answered with a redirect but didn't say where to.");
                    var (location, next) = hop;
                    // Checked again at every hop: the scheme and any key here, the address when its connection is opened.
                    if (!IsHttp(next)) return FetchAnswer.Failed(FetchFault.Own, RedirectScheme);
                    if (KeyShapes.Carries(location, known) || KeyShapes.Carries(next.AbsoluteUri, known))
                        return FetchAnswer.Failed(FetchFault.Own, CarriesAKey);
                    if (onlyHost is not null && !string.Equals(next.IdnHost, onlyHost, StringComparison.OrdinalIgnoreCase))
                        return FetchAnswer.Failed(FetchFault.Own, RedirectedOffHost(next.IdnHost.ToLowerInvariant()));
                    url = next;
                    redirects++;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    return FetchAnswer.Failed(IsTheSourcesSide(response.StatusCode) ? FetchFault.SourceDown : FetchFault.Own,
                        response.StatusCode == HttpStatusCode.Forbidden
                            ? $"{url.Host} refused web_fetch (status 403). Sites often refuse automated readers."
                            : $"{url.Host} answered with status {(int)response.StatusCode}.");

                landedOn?.Invoke(url.IdnHost.ToLowerInvariant());
                return await ReadAsync(url, response, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The handler's own timeout, or a stop: it says so itself, honestly.
            throw;
        }
        catch (Exception e)
        {
            var (fault, error) = Failure(e, url, redirects > 0);
            return FetchAnswer.Failed(fault, error);
        }
    }

    /// <summary>
    /// Sends one request and waits for its response headers for at most <see cref="AnswerWait"/>. The wait covers the headers only:
    /// the timer is gone by the time the body is read. Running out is <see cref="NoAnswerException"/>; the caller's own cancel is
    /// still a cancel.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMessageInvoker invoker, HttpRequestMessage request, CancellationToken ct)
    {
        using var silent = new CancellationTokenSource(AnswerWait, time ?? TimeProvider.System);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, silent.Token);
        try
        {
            return await invoker.SendAsync(request, either.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && silent.IsCancellationRequested)
        {
            throw new NoAnswerException();
        }
    }

    /// <summary>The site took the connection and sent no answer within <see cref="AnswerWait"/>.</summary>
    private sealed class NoAnswerException : Exception;

    /// <summary>
    /// Whether <paramref name="raw"/> passes the checks <c>web_fetch</c> makes before it sends anything: a full http or https address,
    /// at most <see cref="UrlText.MaxLength"/> characters, carrying nothing shaped like a key or any of <paramref name="known"/>. Its
    /// address is checked only when it is fetched (names are not looked up here). For a job's check before its card (Task 8b).
    /// </summary>
    internal static bool Fetchable(string raw, IReadOnlyList<string> known) =>
        Unfetchable(raw) is null && !KeyShapes.Carries(raw, known) && !IsTooLong(raw) && UrlText.Normalize(raw) is not null;

    /// <summary>The answer to a call that has no usable address, or none that is http or https; null when it has one.</summary>
    private static string? Unfetchable(string? raw)
    {
        if (raw is null || ToUri(raw) is not { } parsed) return NeedsUrl;
        return IsHttp(parsed) ? null : OnlyHttp;
    }

    private static async Task<FetchAnswer> ReadAsync(Uri url, HttpResponseMessage response, CancellationToken ct)
    {
        var contentType = response.Content.Headers.ContentType;
        var media = contentType?.MediaType?.ToLowerInvariant();
        var kind = KindOf(media);
        if (kind == Kind.Other)
            return FetchAnswer.Failed(FetchFault.Own, $"{url.Host} sent {media}, which isn't text, so web_fetch can't read it.");

        var buffer = ArrayPool<byte>.Shared.Rent(MaxBytes);
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var total = 0;
            while (total < MaxBytes)
            {
                var n = await body.ReadAsync(buffer.AsMemory(total, MaxBytes - total), ct);
                if (n == 0) break;
                total += n;
            }
            // Full: is there more? One byte more says so; nothing past it is read.
            var cut = total == MaxBytes && await body.ReadAsync(new byte[1], ct) > 0;

            var bytes = buffer.AsSpan(0, total);
            if (media is null && bytes.Contains((byte)0))
                return FetchAnswer.Failed(FetchFault.Own, $"{url.Host} sent something that isn't text, so web_fetch can't read it.");

            var text = EncodingOf(contentType).GetString(bytes).TrimStart('﻿');
            if (kind == Kind.Html)
            {
                // The links are read from the raw HTML, before HtmlText.From reduces it: it drops the tags they sit in.
                var links = HtmlText.Links(text, url);
                if (links.Count > 0)
                {
                    var pageText = HtmlText.From(text);
                    text = LinksBlock(links) + "Text:\n" + (pageText.Length == 0 ? "(The page has no text.)" : pageText);
                }
                else text = HtmlText.From(text);
            }
            if (text.Length == 0) text = "(The page has no text.)";
            return FetchAnswer.Page(cut ? CutNotice + text : text);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// A <c>Links:</c> line, one link per line, then a blank line: cut, at a line end, so it never runs longer than
    /// <see cref="MaxLinksChars"/>. The links come before the text so that the result's cap can never cut them off.
    /// </summary>
    private static string LinksBlock(IReadOnlyList<string> links)
    {
        var block = new StringBuilder("Links:\n");
        foreach (var link in links)
        {
            // The +2 is the line's end and the blank line that closes the block.
            // A link too long for what is left is skipped, not the end: one huge link must not hide the rest.
            if (block.Length + link.Length + 2 > MaxLinksChars) continue;
            block.Append(link).Append('\n');
        }
        return block.Append('\n').ToString();
    }

    private enum Kind { Html, Text, Other }

    private static Kind KindOf(string? media) => media switch
    {
        // No type at all: read as text, unless it turns out to hold NUL bytes.
        null => Kind.Text,
        "text/html" or "application/xhtml+xml" => Kind.Html,
        _ when media.StartsWith("text/", StringComparison.Ordinal) => Kind.Text,
        "application/json" or "application/xml" or "application/javascript" or "application/ecmascript"
            or "application/yaml" or "application/x-yaml" or "application/toml" => Kind.Text,
        _ when media.EndsWith("+json", StringComparison.Ordinal) || media.EndsWith("+xml", StringComparison.Ordinal) => Kind.Text,
        _ => Kind.Other,
    };

    private static Encoding EncodingOf(MediaTypeHeaderValue? contentType)
    {
        var charset = contentType?.CharSet?.Trim('"', '\'', ' ');
        if (string.IsNullOrEmpty(charset)) return Encoding.UTF8;
        try
        {
            return Encoding.GetEncoding(charset);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>
    /// What went wrong, in words that name the host and nothing it resolved to. No exception text goes out. A refused
    /// address is the caller's own fault; anything else (no such host, a name with no address, a failed connection, a
    /// timeout, a broken read) is the site not being reachable. A failed connection, a bad certificate, a site that hung up
    /// before answering and one that never answered each have their own sentence.
    /// </summary>
    private static (FetchFault Fault, string Error) Failure(Exception e, Uri url, bool redirected)
    {
        var prefix = redirected ? "The page redirected to another address. " : "";
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            if (inner is FetchRefusedException refused) return (refused.Reason == FetchRefusal.NoAddress ? FetchFault.SourceDown : FetchFault.Own, prefix + refused.Message);
            if (inner is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData })
                return (FetchFault.SourceDown, prefix + $"web_fetch couldn't find {url.Host}.");
        }
        // What the handler says went wrong, where it says: a site that accepted the connection and went quiet, or hung up before
        // answering, usually blocks automated readers. Any other error keeps the general sentences below.
        return (FetchFault.SourceDown, prefix + e switch
        {
            NoAnswerException => $"{url.Host} accepted the connection but never answered, which usually means it blocks automated readers.",
            HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded } =>
                $"{url.Host} closed the connection without answering, which usually means it blocks automated readers.",
            // The handler's connect timeout reaches here as a cancellation that holds a TimeoutException, not as an HttpRequestException.
            HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } or OperationCanceledException { InnerException: TimeoutException } =>
                $"web_fetch couldn't reach {url.Host}: the connection failed.",
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
                $"web_fetch couldn't open a secure connection to {url.Host}: its certificate wasn't accepted.",
            HttpRequestException => $"web_fetch couldn't get the page from {url.Host}: the connection failed.",
            _ => $"web_fetch couldn't read the page from {url.Host}.",
        });
    }

    /// <summary>
    /// Every secret every source holds, asked afresh for each call. Also what a job's check passes to <see cref="FetchAsync"/>, and what
    /// <c>job_manage</c> checks a check's addresses against before its card (Task 8b): the same list <c>web_fetch</c> itself uses.
    /// </summary>
    internal async Task<IReadOnlyList<string>> KnownSecretsAsync(CancellationToken ct) => (await SecretsAsync(ct)).Known;

    /// <summary>
    /// <see cref="KnownSecretsAsync"/>, and from the same listing the secrets a job's check output is cleaned of
    /// (<see cref="AnswerText.Clean"/>: each source at its own <see cref="IKnownSecrets.ContentFloor"/>).
    /// </summary>
    internal async Task<(IReadOnlyList<string> Known, HeldSecrets Content)> SecretsAsync(CancellationToken ct)
    {
        var all = new List<string>();
        var content = new List<string>();
        foreach (var source in secrets)
        {
            var listed = await source.ListAsync(ct);
            all.AddRange(listed);
            content.AddRange(source.ForContent(listed));
        }
        return (all, HeldSecrets.Of(content));
    }

    /// <summary>The address as the model wrote it, trimmed; null when there is no string <c>url</c>.</summary>
    private static string? ReadRawUrl(string argumentsJson)
    {
        try
        {
            using var args = JsonDocument.Parse(argumentsJson);
            if (args.RootElement.ValueKind != JsonValueKind.Object
                || !args.RootElement.TryGetProperty("url", out var u) || u.ValueKind != JsonValueKind.String) return null;
            return u.GetString()?.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Over <see cref="UrlText.MaxLength"/> characters as written, or once spelled as an address.</summary>
    private static bool IsTooLong(string raw) =>
        raw.Length > UrlText.MaxLength || (ToUri(raw) is { } url && IsHttp(url) && url.AbsoluteUri.Length > UrlText.MaxLength);

    private static Uri? ToUri(string raw) => Uri.TryCreate(raw, UriKind.Absolute, out var url) ? url : null;

    private static bool IsHttp(Uri url) => url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);

    /// <summary>A 5xx, or a 408 or 429: the site's side, and fine on a later try. Any other non-success is about the address.</summary>
    private static bool IsTheSourcesSide(HttpStatusCode status) => (int)status >= 500 || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>
    /// Where a redirect points, as the header gave it and resolved against the address that answered. Read from the
    /// raw header: on Linux a parsed "/path" can come back as a file address.
    /// </summary>
    private static (string Location, Uri Next)? NextUrl(Uri current, HttpResponseMessage response)
    {
        if (!response.Headers.NonValidated.TryGetValues("Location", out var values)) return null;
        var location = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(location)) return null;
        return Uri.TryCreate(current, location, out var next) ? (location, next) : null;
    }
}
