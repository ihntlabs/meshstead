using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>session_search</c>: searches past non-off-record messages across open chats in live rooms visible to the
/// current conversation's entire audience, returning matched excerpts with room, thread, author, and surrounding context.
/// </summary>
public sealed partial class SessionSearchTool : ITool
{
    public const string Name = "session_search";
    public const int MaxQueryChars = 200;
    public const int MaxTerms = 8;
    public const int MaxResultChars = 8000;
    public const int MaxExcerptChars = 320;
    public const int MaxContextExcerptChars = 180;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Search past conversation messages across chats visible to this conversation's audience. Returns matching "
        + "messages with room, thread title, author, timestamp, and surrounding context. Never searches off-the-record "
        + "messages, deleted chats, or chats outside this audience.",
        """{"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":200,"description":"Search words or \"quoted phrases\". All terms must match a message."},"room":{"type":"string","enum":["all","current"],"description":"Search all visible chats ('all', default) or only this room ('current')."},"thread_id":{"type":"string","description":"Optional thread UUID to search inside one specific visible chat."},"role":{"type":"string","enum":["all","person","agent"],"description":"Filter matches by sender kind ('all', 'person', or 'agent')."},"after":{"type":"string","description":"Only return messages on or after this ISO-8601 date/time."},"before":{"type":"string","description":"Only return messages on or before this ISO-8601 date/time."},"include_current":{"type":"boolean","description":"Include the current chat when thread_id is omitted (default false)."},"context":{"type":"integer","minimum":0,"maximum":2,"description":"Visible surrounding messages before and after each match (0-2, default 1)."},"limit":{"type":"integer","minimum":1,"maximum":20,"description":"Maximum number of matches to return (1-20, default 8)."}},"required":["query"],"additionalProperties":false}""",
        ToolEffect.Read,
        MemoryToolset.Timeout,
        Group: ToolGroups.Memory);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var snapshots = services.GetRequiredService<IOrgSnapshotSource>();
        var org = await snapshots.GetAsync(ctx.Org, ct);
        var homeScope = ListStore.HomeScope(ctx);
        var visibility = Visibility.Of(homeScope);

        if (!TryParseArguments(call.ArgumentsJson, ctx, out var parsed, out var error))
            return ToolResult.Fail(error!, visibility);

        if (!org.RoomMembers.TryGetValue(ctx.Room, out var currentRoomMembers))
            return ToolResult.Ok(NoMatchesMessage(homeScope), visibility);

        HashSet<PersonId> effectiveAudience;
        if (homeScope.Kind == ScopeKind.Person)
        {
            if (!currentRoomMembers.Contains(ctx.Speaker))
                return ToolResult.Ok(NoMatchesMessage(homeScope), visibility);
            effectiveAudience = [ctx.Speaker];
        }
        else
        {
            if (!ctx.Audience.All(currentRoomMembers.Contains))
                return ToolResult.Ok(NoMatchesMessage(homeScope), visibility);
            effectiveAudience = [.. currentRoomMembers];
            effectiveAudience.UnionWith(ctx.Audience);
        }

        var reader = services.GetRequiredService<IConversationReader>();
        var hits = await reader.SearchAsync(parsed.SearchOptions, effectiveAudience, org, ct);
        if (hits.Count == 0)
            return ToolResult.Ok(NoMatchesMessage(homeScope), visibility);

        await using var querySession = services.GetRequiredService<IDocumentStore>().QuerySession();
        var formatAuthor = await LoadAuthorFormatterAsync(querySession, ctx.Org.Value, hits, ct);
        return ToolResult.Ok(FormatResults(hits, parsed.SearchOptions.Terms, formatAuthor), visibility);
    }

    private static string NoMatchesMessage(Scope homeScope) => homeScope.Kind == ScopeKind.Room
        ? "No matching past messages found in chats visible to everyone in this room (private chats and narrower rooms are not searched here)."
        : "No matching past messages found.";

    private sealed record ParsedArgs(ConversationSearchOptions SearchOptions);

    private static bool TryParseArguments(string json, TurnContext ctx, out ParsedArgs parsed, out string? error)
    {
        parsed = null!;
        error = null;
        if (!CommandRun.TryParse(json, out var root))
        {
            error = "The arguments must be a JSON object.";
            return false;
        }

        var query = root.TryGetProperty("query", out var qEl) && qEl.ValueKind == JsonValueKind.String
            ? qEl.GetString()?.Trim()
            : null;
        if (string.IsNullOrEmpty(query) || query.Length > MaxQueryChars)
        {
            error = $"Give a \"query\" string (1 to {MaxQueryChars} characters).";
            return false;
        }

        var terms = ParseTerms(query);
        if (terms.Count == 0)
        {
            error = "Give at least one search term in \"query\".";
            return false;
        }

        Guid? onlyRoomId = null;
        if (root.TryGetProperty("room", out var roomEl) && roomEl.ValueKind != JsonValueKind.Null)
        {
            var roomMode = roomEl.ValueKind == JsonValueKind.String ? roomEl.GetString() : null;
            if (roomMode == "current") onlyRoomId = ctx.Room.Value;
            else if (roomMode != "all")
            {
                error = "\"room\" must be \"all\" or \"current\".";
                return false;
            }
        }

        Guid? onlyThreadId = null;
        if (root.TryGetProperty("thread_id", out var threadEl) && threadEl.ValueKind != JsonValueKind.Null)
        {
            if (threadEl.ValueKind != JsonValueKind.String || !Guid.TryParse(threadEl.GetString(), out var tid))
            {
                error = "\"thread_id\" must be a valid thread UUID.";
                return false;
            }
            onlyThreadId = tid;
        }

        AuthorKind? authorKind = null;
        if (root.TryGetProperty("role", out var roleEl) && roleEl.ValueKind != JsonValueKind.Null)
        {
            var role = roleEl.ValueKind == JsonValueKind.String ? roleEl.GetString() : null;
            if (role == "person") authorKind = AuthorKind.Person;
            else if (role == "agent") authorKind = AuthorKind.Agent;
            else if (role != "all")
            {
                error = "\"role\" must be \"all\", \"person\", or \"agent\".";
                return false;
            }
        }

        if (!TryParseTimestamp(root, "after", out var after, out error)
            || !TryParseTimestamp(root, "before", out var before, out error))
        {
            return false;
        }
        if (after is { } a && before is { } b && a > b)
        {
            error = "\"after\" cannot be later than \"before\".";
            return false;
        }

        var includeCurrent = false;
        if (root.TryGetProperty("include_current", out var curEl) && curEl.ValueKind != JsonValueKind.Null)
        {
            if (curEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "\"include_current\" must be a boolean.";
                return false;
            }
            includeCurrent = curEl.GetBoolean();
        }

        var context = 1;
        if (root.TryGetProperty("context", out var ctxEl) && ctxEl.ValueKind != JsonValueKind.Null)
        {
            if (ctxEl.ValueKind != JsonValueKind.Number || !ctxEl.TryGetInt32(out var c) || c is < 0 or > 2)
            {
                error = "\"context\" must be an integer from 0 to 2.";
                return false;
            }
            context = c;
        }

        var limit = 8;
        if (root.TryGetProperty("limit", out var limEl) && limEl.ValueKind != JsonValueKind.Null)
        {
            if (limEl.ValueKind != JsonValueKind.Number || !limEl.TryGetInt32(out var l) || l is < 1 or > 20)
            {
                error = "\"limit\" must be an integer from 1 to 20.";
                return false;
            }
            limit = l;
        }

        var excludeThreadId = onlyThreadId is null && !includeCurrent ? ctx.Thread.Value : (Guid?)null;
        parsed = new ParsedArgs(new ConversationSearchOptions(
            terms, onlyRoomId, onlyThreadId, excludeThreadId, authorKind, after, before, limit, context));
        return true;
    }

    private static bool TryParseTimestamp(JsonElement root, string name, out DateTimeOffset? value, out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            error = $"\"{name}\" must be an ISO-8601 date or timestamp.";
            return false;
        }
        value = dt;
        return true;
    }

    /// <summary>
    /// Splits <paramref name="query"/> into quoted phrases and unquoted words, deduplicating case-insensitively and
    /// keeping at most <see cref="MaxTerms"/> terms.
    /// </summary>
    public static IReadOnlyList<string> ParseTerms(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < query.Length && terms.Count < MaxTerms)
        {
            while (i < query.Length && char.IsWhiteSpace(query[i])) i++;
            if (i >= query.Length) break;

            string token;
            if (query[i] == '"')
            {
                i++;
                var close = query.IndexOf('"', i);
                if (close >= 0)
                {
                    token = query[i..close].Trim();
                    i = close + 1;
                }
                else
                {
                    token = query[i..].Trim();
                    i = query.Length;
                }
            }
            else
            {
                var start = i;
                while (i < query.Length && !char.IsWhiteSpace(query[i]) && query[i] != '"') i++;
                token = query[start..i].Trim();
            }

            if (token.Length > 0 && seen.Add(token))
                terms.Add(token);
        }
        return terms;
    }

    /// <summary>Collapses whitespace and returns an excerpt up to <paramref name="maxChars"/> centered around the earliest matched term.</summary>
    public static string Excerpt(string text, IReadOnlyList<string> terms, int maxChars)
    {
        var compact = Whitespace().Replace(text ?? "", " ").Trim();
        if (compact.Length <= maxChars || maxChars < 10) return compact;

        var earliest = -1;
        foreach (var term in terms)
        {
            var idx = compact.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (earliest < 0 || idx < earliest))
                earliest = idx;
        }

        if (earliest < 0 || earliest < maxChars / 2)
            return compact[..(maxChars - 3)].TrimEnd() + "...";

        var start = Math.Max(0, earliest - maxChars / 3);
        var available = maxChars - (start > 0 ? 3 : 0);
        if (start + available >= compact.Length)
            return "..." + compact[^Math.Min(compact.Length, maxChars - 3)..].TrimStart();

        var sliceLen = Math.Max(1, available - 3);
        return (start > 0 ? "..." : "") + compact.Substring(start, sliceLen).Trim() + "...";
    }

    private static async Task<Func<MessageRecord, string>> LoadAuthorFormatterAsync(
        IQuerySession session, Guid orgId, IReadOnlyList<ConversationSearchHit> hits, CancellationToken ct)
    {
        var personIds = new HashSet<Guid>();
        var agentIds = new HashSet<string>(StringComparer.Ordinal);

        void Collect(MessageRecord msg)
        {
            if (msg.AuthorKind == AuthorKind.Person && Guid.TryParse(msg.AuthorId, out var pid))
                personIds.Add(pid);
            else if (msg.AuthorKind == AuthorKind.Agent && !string.IsNullOrWhiteSpace(msg.AuthorId))
                agentIds.Add(msg.AuthorId);
        }

        foreach (var hit in hits)
        {
            Collect(hit.Message);
            foreach (var b in hit.Before) Collect(b);
            foreach (var a in hit.After) Collect(a);
        }

        var people = personIds.Count == 0
            ? new Dictionary<Guid, string>()
            : (await session.LoadManyAsync<Person>(ct, personIds))
                .Where(p => p.OrgId == orgId)
                .ToDictionary(p => p.Id, p => p.DisplayName);

        var agents = agentIds.Count == 0
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : (await session.LoadManyAsync<AgentDefinition>(ct, agentIds))
                .Where(a => a.OrgId == orgId)
                .ToDictionary(a => a.Id, a => a.DisplayName, StringComparer.Ordinal);

        return msg => msg.AuthorKind switch
        {
            AuthorKind.Person when Guid.TryParse(msg.AuthorId, out var pid) && people.TryGetValue(pid, out var pName) => pName,
            AuthorKind.Agent when agents.TryGetValue(msg.AuthorId, out var aName) => aName,
            AuthorKind.Agent => msg.AuthorId,
            AuthorKind.Job => JobPosts.Label(msg.Job),
            AuthorKind.Process => ProcessPosts.Label(msg.Process),
            AuthorKind.Subagent => SubagentPosts.Label(msg.Subagent),
            _ => "Someone",
        };
    }

    private static string FormatResults(IReadOnlyList<ConversationSearchHit> hits, IReadOnlyList<string> terms, Func<MessageRecord, string> formatAuthor)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Found {hits.Count} matching {(hits.Count == 1 ? "message" : "messages")} (newest first):");
        var shown = 0;

        foreach (var hit in hits)
        {
            var entry = new StringBuilder();
            var roomLabel = hit.RoomKind == RoomKind.Private
                ? $"Direct chat ({hit.RoomName})"
                : $"Room \"{hit.RoomName}\"";
            var threadTitle = string.IsNullOrWhiteSpace(hit.ThreadTitle) ? "Untitled chat" : hit.ThreadTitle;
            entry.AppendLine($"[{roomLabel} | Chat \"{threadTitle}\" ({hit.Message.ThreadId:D}) | {hit.Message.At.ToUniversalTime():yyyy-MM-dd HH:mm}Z]");
            foreach (var b in hit.Before)
                entry.AppendLine($"  before - {formatAuthor(b)}: {Excerpt(b.Text, [], MaxContextExcerptChars)}");
            entry.AppendLine($"  * {formatAuthor(hit.Message)}: {Excerpt(hit.Message.Text, terms, MaxExcerptChars)}");
            foreach (var a in hit.After)
                entry.AppendLine($"  after  - {formatAuthor(a)}: {Excerpt(a.Text, [], MaxContextExcerptChars)}");

            if (shown > 0 && sb.Length + entry.Length + 60 > MaxResultChars)
            {
                sb.AppendLine($"(Truncated at {shown} of {hits.Count} matches; narrow query or set lower limit.)");
                break;
            }
            sb.Append(entry);
            shown++;
        }

        return sb.ToString().TrimEnd();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
