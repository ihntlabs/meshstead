using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Knowledge;

internal static class KnowledgeToolHelper
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static Visibility ResultVisibility(TurnContext ctx) =>
        Visibility.Of(MemoryStore.ScopeOf(ctx));

    public static string? GetString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var val)
        && val.ValueKind == JsonValueKind.String
            ? val.GetString()?.Trim()
            : null;

    public static int? GetInt(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var val)
        && val.ValueKind == JsonValueKind.Number
        && val.TryGetInt32(out var num)
            ? num
            : null;

    public static JsonElement ParseArgs(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    public static async Task<IReadOnlyList<KnowledgeCollection>> LoadUsableAsync(
        IServiceProvider services, TurnContext ctx, OrgSnapshot org, CancellationToken ct)
    {
        await using var q = services.GetRequiredService<IDocumentStore>().QuerySession();
        var agent = await q.LoadAsync<AgentDefinition>(ctx.Agent.Value, ct);
        var store = services.GetRequiredService<KnowledgeStore>();
        return await store.UsableCollectionsForTurnAsync(ctx, agent?.KnowledgeCollectionIds, org, ct);
    }

    public static KnowledgeCollection? FindCollection(IReadOnlyList<KnowledgeCollection> usable, string identifier)
    {
        if (Guid.TryParse(identifier, out var id))
            return usable.FirstOrDefault(c => c.Id == id);
        return usable.FirstOrDefault(c => string.Equals(c.Slug, identifier, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class KnowledgeSearchTool : ITool
{
    public ToolDefinition Definition { get; } = new(
        KnowledgeTools.Search,
        "Search across your accessible knowledge collections using hybrid full-text and semantic search.",
        """{"type":"object","properties":{"query":{"type":"string","maxLength":300,"description":"Search query text."},"collection":{"type":"string","description":"Optional collection slug or ID to restrict search to."},"tag":{"type":"string","description":"Optional tag to filter by."},"limit":{"type":"integer","minimum":1,"maximum":30,"description":"Maximum chunks to return (default 10)."}},"additionalProperties":false}""",
        ToolEffect.Read,
        KnowledgeToolHelper.Timeout,
        Group: ToolGroups.Knowledge);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var home = KnowledgeToolHelper.ResultVisibility(ctx);
        var args = KnowledgeToolHelper.ParseArgs(call.ArgumentsJson);
        var query = KnowledgeToolHelper.GetString(args, "query") ?? "";
        var collectionFilter = KnowledgeToolHelper.GetString(args, "collection");
        var tag = KnowledgeToolHelper.GetString(args, "tag");
        var limit = KnowledgeToolHelper.GetInt(args, "limit") ?? KnowledgeStore.DefaultSearchLimit;

        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(tag))
            return ToolResult.Fail("Provide a search \"query\" or \"tag\".", home);

        float[]? qVector = null;
        string? qKey = null;
        if (!string.IsNullOrWhiteSpace(query))
        {
            await using var q = services.GetRequiredService<IDocumentStore>().QuerySession();
            var thread = await q.LoadAsync<ConversationThread>(ctx.Thread.Value, ct);
            var offRecord = thread?.OffRecord == true
                || (await q.LoadAsync<TurnRecord>(ctx.Turn.Value, ct) is { } turn
                    && await q.LoadAsync<MessageRecord>(turn.TriggerMessageId, ct) is { OffRecord: true });
            if (!offRecord)
            {
                var embedder = services.GetRequiredService<IEmbedder>();
                var secrets = services.GetServices<IKnownSecrets>();
                (qVector, qKey) = await MemoryQueryScrubber.EmbedQueryAsync(ctx.Org.Value, query, embedder, secrets, ct);
            }
        }

        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        var usable = await KnowledgeToolHelper.LoadUsableAsync(services, ctx, org, ct);
        if (usable.Count == 0)
            return ToolResult.Ok("No knowledge collections are accessible in this conversation.", home);

        IReadOnlyList<Guid> targetIds;
        if (!string.IsNullOrWhiteSpace(collectionFilter))
        {
            var match = KnowledgeToolHelper.FindCollection(usable, collectionFilter);
            if (match is null)
                return ToolResult.Fail($"Knowledge collection '{collectionFilter}' was not found or is not accessible here.", home);
            targetIds = [match.Id];
        }
        else
        {
            targetIds = [.. usable.Select(c => c.Id)];
        }

        var store = services.GetRequiredService<KnowledgeStore>();
        var hits = await store.SearchAsync(ctx.Org, targetIds, query, qVector, qKey, ct, tag, limit);
        if (hits.Count == 0)
            return ToolResult.Ok("No matching knowledge chunks found.", home);

        var byId = usable.ToDictionary(c => c.Id);
        var sb = new StringBuilder();
        var citations = new List<KnowledgeCitationOutput>();
        var seenCitations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hit in hits)
        {
            var col = byId.GetValueOrDefault(hit.CollectionId);
            var slug = col?.Slug ?? hit.CollectionId.ToString();
            var heading = string.IsNullOrWhiteSpace(hit.HeadingPath) ? "" : $" > {hit.HeadingPath}";
            sb.Append('[').Append(slug).Append("] ").Append(hit.DocumentPath).Append(heading)
                .Append(" — ").AppendLine(hit.DocumentTitle);
            sb.AppendLine(hit.Text);
            sb.AppendLine();

            if (col is not null && citations.Count < 5)
            {
                var headingKey = string.IsNullOrWhiteSpace(hit.HeadingPath) ? null : hit.HeadingPath.Trim();
                var key = $"{col.Id:N}|{hit.DocumentPath}|{headingKey}";
                if (seenCitations.Add(key))
                    citations.Add(new KnowledgeCitationOutput(col.Id, col.Slug, col.Name, hit.DocumentPath, hit.DocumentTitle, headingKey));
            }
        }

        return ToolResult.Ok(sb.ToString().TrimEnd(), home) with { Outputs = citations };
    }
}

public sealed class KnowledgeListTool : ITool
{
    public ToolDefinition Definition { get; } = new(
        KnowledgeTools.List,
        "List accessible knowledge collections, or list documents inside a specific collection.",
        """{"type":"object","properties":{"collection":{"type":"string","description":"Optional collection slug or ID. Omit to list accessible collections."}},"additionalProperties":false}""",
        ToolEffect.Read,
        KnowledgeToolHelper.Timeout,
        Group: ToolGroups.Knowledge);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var home = KnowledgeToolHelper.ResultVisibility(ctx);
        var args = KnowledgeToolHelper.ParseArgs(call.ArgumentsJson);
        var collectionFilter = KnowledgeToolHelper.GetString(args, "collection");

        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        var usable = await KnowledgeToolHelper.LoadUsableAsync(services, ctx, org, ct);
        if (usable.Count == 0)
            return ToolResult.Ok("No knowledge collections are accessible in this conversation.", home);

        if (string.IsNullOrWhiteSpace(collectionFilter))
        {
            var lines = usable.Select(c =>
            {
                var desc = string.IsNullOrWhiteSpace(c.Description) ? "" : $" — {c.Description}";
                return $"{c.Slug} | {c.Name} | {c.ScopeKind.ToString().ToLowerInvariant()} | {c.DocumentCount} docs{desc}";
            });
            return ToolResult.Ok(string.Join("\n", lines), home);
        }

        var target = KnowledgeToolHelper.FindCollection(usable, collectionFilter);
        if (target is null)
            return ToolResult.Fail($"Knowledge collection '{collectionFilter}' was not found or is not accessible here.", home);

        var store = services.GetRequiredService<KnowledgeStore>();
        var docs = await store.ListDocumentsAsync(ctx.Org.Value, target.Id, ct);
        if (docs.Count == 0)
            return ToolResult.Ok($"Collection '{target.Slug}' has no documents.", home);

        var docLines = docs.Select(d =>
        {
            var tags = d.Tags.Count > 0 ? $" [tags: {string.Join(", ", d.Tags)}]" : "";
            return $"{d.Path} | {d.Title}{tags}";
        });
        return ToolResult.Ok(string.Join("\n", docLines), home);
    }
}

public sealed class KnowledgeReadTool : ITool
{
    public const int DefaultMaxChars = 16_000;
    public const int MaxReadChars = 32_000;

    public ToolDefinition Definition { get; } = new(
        KnowledgeTools.Read,
        "Read the full content (or a character slice) of a document in an accessible knowledge collection.",
        """{"type":"object","properties":{"collection":{"type":"string","description":"Collection slug or ID."},"path":{"type":"string","description":"Document path within the collection."},"offset":{"type":"integer","minimum":0,"description":"Character offset to start reading from (default 0)."},"limit":{"type":"integer","minimum":1,"maximum":32000,"description":"Maximum characters to return (default 16000)."}},"required":["collection","path"],"additionalProperties":false}""",
        ToolEffect.Read,
        KnowledgeToolHelper.Timeout,
        Group: ToolGroups.Knowledge);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var home = KnowledgeToolHelper.ResultVisibility(ctx);
        var args = KnowledgeToolHelper.ParseArgs(call.ArgumentsJson);
        var collectionFilter = KnowledgeToolHelper.GetString(args, "collection");
        var rawPath = KnowledgeToolHelper.GetString(args, "path");
        var offset = Math.Max(0, KnowledgeToolHelper.GetInt(args, "offset") ?? 0);
        var limit = Math.Clamp(KnowledgeToolHelper.GetInt(args, "limit") ?? DefaultMaxChars, 1, MaxReadChars);

        if (string.IsNullOrWhiteSpace(collectionFilter))
            return ToolResult.Fail("Provide \"collection\".", home);
        if (!KnowledgeDocument.TryNormalizePath(rawPath, out var path, out var pathError))
            return ToolResult.Fail(pathError ?? "Invalid document path.", home);

        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        var usable = await KnowledgeToolHelper.LoadUsableAsync(services, ctx, org, ct);
        var target = KnowledgeToolHelper.FindCollection(usable, collectionFilter);
        if (target is null)
            return ToolResult.Fail($"Knowledge collection '{collectionFilter}' was not found or is not accessible here.", home);

        var store = services.GetRequiredService<KnowledgeStore>();
        var doc = await store.GetDocumentByPathAsync(ctx.Org.Value, target.Id, path, ct);
        if (doc is null)
            return ToolResult.Fail($"Document '{path}' was not found in collection '{target.Slug}'.", home);

        var sb = new StringBuilder();
        sb.Append("Title: ").AppendLine(doc.Title);
        sb.Append("Collection: ").AppendLine(target.Slug);
        sb.Append("Path: ").AppendLine(doc.Path);
        if (doc.Tags.Count > 0)
            sb.Append("Tags: ").AppendLine(string.Join(", ", doc.Tags));
        if (doc.Aliases.Count > 0)
            sb.Append("Aliases: ").AppendLine(string.Join(", ", doc.Aliases));
        if (doc.Links.Count > 0)
            sb.Append("Links: ").AppendLine(string.Join(", ", doc.Links));
        sb.AppendLine();

        var content = doc.Content ?? "";
        if (offset >= content.Length)
        {
            sb.Append($"[Offset {offset} is at or beyond document length {content.Length}.]");
            var earlyCitations = new ToolOutput[]
            {
                new KnowledgeCitationOutput(target.Id, target.Slug, target.Name, doc.Path, doc.Title),
            };
            return ToolResult.Ok(sb.ToString(), home) with { Outputs = earlyCitations };
        }

        var take = Math.Min(limit, content.Length - offset);
        sb.Append(content.AsSpan(offset, take));
        if (offset + take < content.Length)
        {
            sb.AppendLine();
            sb.Append($"[Truncated: showing chars {offset}..{offset + take} of {content.Length}. Pass offset={offset + take} to continue.]");
        }

        var readCitations = new ToolOutput[]
        {
            new KnowledgeCitationOutput(target.Id, target.Slug, target.Name, doc.Path, doc.Title),
        };
        return ToolResult.Ok(sb.ToString(), home) with { Outputs = readCitations };
    }
}
