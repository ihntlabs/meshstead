using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// The floor under every admin answer (spec 2026-11-18, section 3.1 invariant 8, and decision 5): an admin route returns no title, text
/// or file name, none of a job's content (its name, instruction, check, script, output, or the sentence a run failed or paused with),
/// and no count per chat, per room or per person's private room. A job's schedule in words, next run and last outcome are operating
/// facts, so <c>Schedule</c> is allowed; <c>Reason</c> is not (the owner's row carries a stored sentence under that name). After this
/// test a field like the ones the earlier admin slices removed cannot come back without an allowlist entry that says why.
/// <para>
/// <b>What is read.</b> Every method of Meshstead.Web that carries a <c>[Wolverine*]</c> HTTP attribute (as
/// <see cref="ReturnTypeTests"/> finds endpoints) and whose method or class carries <c>[Authorize(Policy = Policies.Admin)]</c>, found
/// by reflection and not from endpoint metadata. The endpoint's answer type is walked through <c>Task</c>, the first element of a
/// tuple, lists (by their <c>IEnumerable&lt;T&gt;</c>, so a Meshstead class that derives from <c>List&lt;T&gt;</c> is read too), arrays,
/// nullable values, <c>[JsonDerivedType]</c> subtypes, the members of an interface and its base interfaces, and every nested type of a
/// Meshstead assembly. A name is split into words (<c>PauseReason</c>, <c>pause_reason</c> and <c>ThreadID</c> are read as words), on its
/// C# spelling and its wire name. A content word (title, text, name, error, reason, output, result, stdout, file, summary, and the rest of
/// <see cref="ContentWords"/>) bans a member that can hold text (a string, a <c>Uri</c>, or a list of them) wherever it stands in the
/// name, so <c>JobName</c>, <c>LastError</c>, <c>TitleHtml</c> and <c>PauseReason</c> are found; a number, an id, a flag, a date or an enum
/// cannot hold text, so <c>OutputTokens</c> and <c>ErrorCount</c> pass. A job-content word (<see cref="JobContentWords"/>) bans a member of
/// any type wherever it stands (<c>InstructionLength</c>). Digits and acronyms split off (<c>Title2</c>, <c>HTMLTitle</c>); <c>-ies</c> folds to <c>-y</c>. A
/// chat, thread, message, turn or conversation in a name bans a number, an id, a key or a list under it (<c>MessagesCount</c>,
/// <c>ChatsTotal</c>, <c>ThreadKey</c>, <c>thread_id</c>), whatever the neutral part of the name.
/// A leaf must be a scalar (numbers, strings, <c>Guid</c>, dates and times, enums) or a Meshstead type: anything else (<c>JsonArray</c>,
/// <c>IEnumerable</c>, a tuple, <c>ProblemDetails</c>, <c>object</c>) is read as <c>(opaque T)</c>, since it can hold anything.
/// Every dictionary is flagged, because a map keyed by room or person is a value per room or per person. Each finding names the route
/// and the field path that reaches it. An endpoint marked <c>[EmptyResponse]</c> answers nothing, and the side effects a tuple carries
/// after its first element (<c>IStorageAction</c>, <c>IMartenOp</c>, <c>OutgoingMessages</c>, cascaded messages) are not answers.
/// An <see cref="IResult"/> cannot be walked: those methods are listed by name with the test that pins their body, and, where the body
/// is a view type, the view type that is walked in its place.
/// </para>
/// <para>
/// <b>What it cannot do.</b> It judges names and types, not meaning: a field called <c>Status</c> that holds a job's name passes, so does
/// free text in a neutral name (<c>Warnings</c> is listed, <c>Items</c> would not be), and so does a count per room under a name with
/// no chat, thread, message or turn in it (<c>(Guid RoomId, int Activity)</c>). It does not read refusal text, hub sends or logs. It
/// does not read a bare answer that is a scalar or a list of scalars (<c>Task&lt;string&gt;</c> answering a name), nor a method that
/// returns void or <c>Task</c> and writes its own body to an <c>HttpResponse</c>; no admin endpoint does either today, and one that did
/// would need its own exact-body test. It
/// covers the admin-policy routes only. A route that is not admin-policy but can be called by an admin and returns history must be
/// added to the review by hand: today those are the <c>Audience.InlineGate</c> routes of <see cref="EndpointAuthorizationTests"/> (a
/// room's owner or any admin: <c>DELETE /api/rooms/{roomId}</c>, <c>DELETE /api/threads/{threadId}</c>, the rename and the approval
/// routes), which answer nothing, a status or a refusal. The room and thread downloads are <c>Audience.Member</c> routes and refuse an
/// admin who is not in the room (<c>DownloadRoom.cs</c>, <c>DownloadThread.cs</c>), so an admin does not reach them as an admin. A new
/// admin route needs no entry here: it is read as soon as it carries the policy. A new route that is gated inline is not read at all,
/// so its answer needs its own exact-keys test.
/// </para>
/// </summary>
public class AdminAnswerTests
{
    /// <summary>
    /// A route that must be found in both lists, as <see cref="EndpointAuthorizationTests"/> does with <c>GET /api/setup/status</c>: it
    /// proves reflection and the audience table both read the admin routes, so that zero found cannot pass. Nothing here counts routes:
    /// the equality with the table (<see cref="the_endpoints_read_are_the_admin_rows_of_the_audience_table"/>) is exact, route for route,
    /// whether a branch adds an admin route or removes one.
    /// </summary>
    private const string ControlRoute = "GET /api/admin/jobs";

    // ---- the rule ----

    /// <summary>
    /// Words that make a member content when any word of its name (or its wire name) is one of them, singular or plural, and the member
    /// can hold text (<see cref="CanHoldText"/>): a title, text, a name, a file, a note, a stored sentence, what a job produced, or the
    /// sentence a run failed or paused with. A number or an id cannot hold text, so <c>OutputTokens</c> and <c>ErrorCount</c> pass
    /// by type, and <c>JobOutput</c>, <c>LastResult</c>, <c>Stdout</c> and <c>TitleHtml</c> are found by word. (<c>subject</c> is left out:
    /// it names a person's id on the audit rows.)
    /// </summary>
    private static readonly HashSet<string> ContentWords = new(StringComparer.Ordinal)
    {
        // A title, text or file name (invariant 8).
        "title", "heading", "caption", "text", "body", "content", "note", "comment", "name", "label", "path", "file", "filename",
        "message", "msg", "summary", "description", "desc", "detail", "info", "preview", "excerpt", "snippet", "html", "topic",
        "prompt", "soul", "persona",
        // What a job produced, or the sentence it failed or paused with (decision 5).
        "output", "result", "response", "answer", "reply", "log", "stdout", "stderr", "transcript",
        "reason", "why", "refusal", "error", "err", "exception", "failure", "fault", "problem", "warning",
        // A job's content by another name.
        "instruction", "script", "cron", "once", "check", "command", "goal", "query",
    };

    /// <summary>Words that are a job's content in a member of any type, wherever they stand in a name: a count of an instruction's words is still about the instruction.</summary>
    private static readonly HashSet<string> JobContentWords = new(StringComparer.Ordinal) { "instruction", "script", "cron" };

    /// <summary>A word that makes a number (a count) a count of history: a number of chats, messages or turns can be kept per chat.</summary>
    private static readonly HashSet<string> HistoryCountWords = new(StringComparer.Ordinal) { "chat", "thread", "message", "turn", "conversation", "msg" };

    /// <summary>A word that makes an id, a key or a list a handle on a chat's history, or on a run: an admin who holds it could ask for the content elsewhere.</summary>
    private static readonly HashSet<string> HistoryIdWords = new(StringComparer.Ordinal) { "chat", "thread", "message", "turn", "conversation", "msg", "run" };

    /// <summary>
    /// The one allowed use of each banned name: the type that carries it, the property, the routes that reach it, and the reason. Exact both
    /// ways. An entry whose type and property are found on a route it does not list fails (a new route that reuses the type is a new
    /// decision), an entry that matches nothing on a route it lists fails (so the list only shrinks when a field or a route goes), a
    /// name found that is not listed fails, and an entry with no reason fails. A reviewer reads this list as the list of what an admin can see.
    /// </summary>
    private static readonly Allowance[] Allowed =
    [
        new("AdminJobRow", "OwnerName", ["GET /api/admin/jobs"],
            "The display name of the person whose job it is: decision 5 lets an admin see whose a job is, and the row carries no name of the job itself."),
        new("AdminStandingApprovalView", "OwnerName", ["GET /api/admin/standing-approvals"],
            "The display name of the person whose rule it is: decision 5 lets an admin see whose a rule is, so any rule can be taken back."),
        new("NetworkEntryView", "AllowedByName", ["GET /api/admin/network"],
            "The display name of the person of the org who allowed an address on its network (\"Someone\" when they are gone): decision 5 lets an admin see whose a thing is, as OwnerName does."),
        new("AdminStandingApprovalView", "Label", ["GET /api/admin/standing-approvals"],
            "Fixed words from the tool around a host or a list's name, and null unless the admin may see the rule's target themselves (VisibilityPolicy.CanSee); StandingApprovalTests (Authority) pin both cases."),
        new("SoulTemplate", "Title", ["GET /api/admin/soul-templates"],
            "A starting soul shipped with the product (templates/souls/*.md next to the app, read once), not anything a person wrote."),
        new("SoulTemplate", "Summary", ["GET /api/admin/soul-templates"],
            "The one-line summary of a starting soul shipped with the product (templates/souls/*.md next to the app, read once), not anything a person wrote."),
        new("SoulTemplate", "Soul", ["GET /api/admin/soul-templates"],
            "The text of a starting soul shipped with the product (templates/souls/*.md next to the app, read once), not anything a person wrote."),
        new("RoomView", "Name", ["GET /api/admin/rooms"],
            "A shared room's name, which an admin must read to manage the room's people. This route lists shared rooms only and never a private room; a route that lists other rooms is a new decision."),
        new("ProviderView", "Name", ["GET /api/admin/provider-settings"],
            "The name an admin gave a model provider's connection (for example \"anthropic\"): configuration, not a person's content."),
        new("ProviderModels", "Error", ["GET /api/admin/providers/{name}/models"],
            "Why a model provider could not be asked: the provider's own error words or a fixed sentence (an unreadable key, a timeout), scrubbed of the key. The request is the provider's model list, so it carries nothing of a chat or a job."),
        new("ToolListing", "Name", ["GET /api/admin/tools"],
            "The name of a tool the product registered, so an admin can tick which tools an agent may call: a constant of the build."),
        new("ToolListing", "Description", ["GET /api/admin/tools"],
            "The description of a tool the product registered (IToolCatalog), written in the build, so an admin can tell what the tool does: a constant of the build."),
        new("ToolListing", "Note", ["GET /api/admin/tools"],
            "A fixed hint written by the build (AdminToolsEndpoint.SearchNotSetUp) that says how to turn a tool on, set only while the org has not chosen a search service: never a person's text."),
        new("SandboxView", "Problem", ["GET /api/admin/sandbox"],
            "Why the sandbox could not be reached: the sandbox host's own error words or a fixed sentence, from the status call. An operating fact about the sandbox, which carries nothing of a chat or a job."),
        new("SandboxView", "IsolationReason", ["GET /api/admin/sandbox"],
            "The one sentence the sandbox gives for what its machines are (the doctor's fixed sentence, such as \"microVMs are not set up on this computer\", or that every check passed): an operating fact about the sandbox, which carries nothing of a chat or a job."),
        new("WorkspaceNetworkView", "ByName", ["GET /api/admin/sandbox"],
            "The display name of the admin who last turned the org's workspace network on or off (\"Someone\" when they are gone): decision 5 lets an admin see whose a thing is, as OwnerName does."),
        new("SandboxView", "Warnings", ["GET /api/admin/sandbox"],
            "The warnings the sandbox reports about its own setup, plus a fixed sentence when it needs an update: operating facts about the sandbox, not a person's content."),
        new("ThreadDeletionTotal", "Chats", ["GET /api/admin/thread-deletions"],
            "One total for the whole org over a window (Task 3), never per chat, room or person; the exact body is pinned in AdminRoomListsTests, and a per-chat count would need a new field and fail here."),
        new("PlatformPromptView", "NameLine", ["GET /api/agents/{id}/platform-prompt"],
            "The line that tells the agent who it is, built from the agent's own display name and its org's name (PromptBuilder.NameLine): admin configuration of the agent and the org, not a person's content."),
        new("PromptBlock", "Title", ["GET /api/agents/{id}/platform-prompt"],
            "The heading of one of the product's own prompt blocks (PlatformPrompt.For), a sentence of the build with placeholders, not a person's content."),
        new("PromptBlock", "Text", ["GET /api/agents/{id}/platform-prompt"],
            "The text of one of the product's own prompt blocks (PlatformPrompt.For), sentences of the build with placeholders, not a person's content."),
    ];

    private sealed record Allowance(string Type, string Property, string[] Routes, string Reason);

    /// <summary>
    /// The admin endpoints whose answer is an <see cref="IResult"/>, which reflection cannot walk, with the test that pins what each
    /// answers. The test is looked up in this assembly (the one that reflects), as a <c>[Fact]</c> of that class, so a rename fails here.
    /// <c>Body</c> is the view the endpoint answers with when it answers one: that type is walked as if the endpoint returned it, and the
    /// pinning test asserts the real body has exactly that type's keys. Null when it answers no body.
    /// </summary>
    private static readonly (Type Endpoint, string Method, Type? Body, Type PinnedIn, string PinnedBy, string Why)[] ResultAnswers =
    [
        (typeof(AgentPlatformPromptEndpoint), nameof(AgentPlatformPromptEndpoint.Get), typeof(PlatformPromptView), typeof(Api.AgentPlatformPromptTests),
            nameof(Api.AgentPlatformPromptTests.shows_the_blocks_that_apply_to_this_agent),
            "Answers the product's own prompt sentences with placeholders, built from the agent's definition; no chat, job or person content."),
    ];

    // ---- finding the endpoints ----

    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private sealed record AdminEndpoint(Type Type, MethodInfo Method, string Route)
    {
        public string Name => $"{Type.Name}.{Method.Name}";
    }

    private static bool IsAdminPolicy(MemberInfo m) => m.GetCustomAttributes<AuthorizeAttribute>(inherit: false).Any(a => a.Policy == Policies.Admin);

    /// <summary>Every <c>[Wolverine*]</c> HTTP method of <paramref name="types"/> whose method or class carries the admin policy, with its "VERB pattern".</summary>
    private static List<AdminEndpoint> AdminEndpoints(IEnumerable<Type> types) => types
        .Where(t => t.GetCustomAttribute<CompilerGeneratedAttribute>() is null)
        .SelectMany(t => t.GetMethods(Declared)
            .Where(m => IsAdminPolicy(m) || IsAdminPolicy(t))
            .SelectMany(m => m.GetCustomAttributes<WolverineHttpMethodAttribute>().Select(a => new AdminEndpoint(t, m, $"{a.HttpMethod} {a.Template}"))))
        .ToList();

    private static readonly IReadOnlyList<Type> WebTypes = typeof(Program).Assembly.GetTypes().ToList();

    // ---- walking an answer ----

    /// <summary>One thing found: the route that answers it, the field path from the answer down to it, and the type and property (or "Owner.Member" and "(opaque T)") an allowlist entry names.</summary>
    private sealed record Finding(string Route, string Path, string Type, string Property, string Why)
    {
        public string Describe() => $"{Route}: {Path}: {Why}";
    }

    private sealed class Walk
    {
        public List<Finding> Found { get; } = [];
        /// <summary>Every Meshstead type reached by any endpoint (for the controls).</summary>
        public HashSet<Type> Seen { get; } = [];
    }

    private static bool IsOurs(Type t) => t.Assembly.GetName().Name!.StartsWith("Meshstead", StringComparison.Ordinal);

    private static Type Bare(Type t) => Nullable.GetUnderlyingType(t) ?? t;

    private static bool IsNumber(Type type) =>
        Bare(type) is var u && (u == typeof(int) || u == typeof(long) || u == typeof(short) || u == typeof(uint) || u == typeof(ulong)
            || u == typeof(ushort) || u == typeof(byte) || u == typeof(sbyte) || u == typeof(decimal) || u == typeof(double) || u == typeof(float));

    private static bool IsDateOrTime(Type type) =>
        Bare(type) is var u && (u == typeof(DateTime) || u == typeof(DateTimeOffset) || u == typeof(DateOnly) || u == typeof(TimeOnly) || u == typeof(TimeSpan));

    /// <summary>A value that is a plain scalar on the wire: nothing in it can hold a name, a sentence or a list.</summary>
    private static bool IsScalar(Type type) =>
        Bare(type) is var u && (u.IsPrimitive || u.IsEnum || u == typeof(string) || u == typeof(decimal) || u == typeof(Guid) || u == typeof(Uri) || IsDateOrTime(u));

    /// <summary>The element types of a type that enumerates (by <c>IEnumerable&lt;T&gt;</c>), or empty when it does not. A string does not.</summary>
    private static Type[] Elements(Type t) => t == typeof(string)
        ? []
        : new[] { t }.Concat(t.GetInterfaces()).Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .Select(i => i.GetGenericArguments()[0]).Distinct().ToArray();

    /// <summary>The key and value types of a dictionary type, or null when it is not one.</summary>
    private static Type[]? DictionaryTypes(Type t) => new[] { t }.Concat(t.GetInterfaces())
        .Where(i => i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(IDictionary<,>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)))
        .Select(i => i.GetGenericArguments()).FirstOrDefault();

    /// <summary>The words of a name, lower-case, plurals folded to singular: <c>PauseReason</c>, <c>pause_reason</c>, <c>HTMLTitle</c> and <c>Title2</c> split at case, acronym, digit, underscore, hyphen and space.</summary>
    private static List<string> Words(string name) =>
        Regex.Split(name, "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[A-Za-z])(?=[0-9])|(?<=[0-9])(?=[A-Za-z])|[_\\-\\s]+")
            .Where(w => w.Length > 0).Select(w => w.ToLowerInvariant())
            .Select(w => w.Length > 4 && w.EndsWith("ies", StringComparison.Ordinal) ? w[..^3] + "y"
                : w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) ? w[..^1] : w).ToList();

    private static string Pretty(Type t) => t.IsGenericType
        ? $"{t.Name[..t.Name.IndexOf('`')]}<{string.Join(", ", t.GetGenericArguments().Select(Pretty))}>"
        : t.IsArray ? $"{Pretty(t.GetElementType()!)}[]" : t.Name;

    /// <summary>A member that can write words into the answer: a string, a <c>Uri</c>, or a list or array of them.</summary>
    private static bool CanHoldText(Type type) => Bare(type) is var t && (t == typeof(string) || t == typeof(Uri) || Elements(t).Any(CanHoldText));

    /// <summary>Why a property of this name and type may not be in an admin answer, or null. Both the CLR name and the wire name are read, as words.</summary>
    private static string? BannedBecause(string clrName, string? wireName, Type type)
    {
        foreach (var name in new[] { clrName, wireName }.Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).Distinct())
        {
            var words = Words(name);
            if (words.Count == 0) continue;
            // Dates, times, flags and enums say when or whether, or one of a fixed few, not what: LastMessageAt, HasMessages, PauseReason
            // as an enum and MessageKind are neither text nor a handle on a chat.
            if (IsDateOrTime(type) || Bare(type) == typeof(bool) || Bare(type).IsEnum) continue;
            if (words.FirstOrDefault(JobContentWords.Contains) is { } jc) return $"\"{name}\" is about a job's {jc}";
            if (CanHoldText(type) && words.FirstOrDefault(ContentWords.Contains) is { } cw)
                return $"\"{name}\" holds text and has the content word \"{cw}\" in it: a title, a name, a job's content or output, or the sentence a failure or pause left";

            if (IsNumber(type))
            {
                if (words.Any(HistoryCountWords.Contains)) return $"\"{name}\" is a count of chats, messages or turns";
            }
            else if (words.Any(HistoryIdWords.Contains))
            {
                return $"\"{name}\" is the id, the key or a list of a chat, message, turn or run";
            }
        }
        return null;
    }

    private static bool Reads(MemberInfo m) => m.GetCustomAttribute<JsonIncludeAttribute>() is not null;

    /// <summary>
    /// Walks <paramref name="type"/>, the type of <paramref name="member"/> on <paramref name="owner"/> (the endpoint, for the answer itself),
    /// reached at field <paramref name="path"/>. <paramref name="seen"/> is this one endpoint's set, so a type reused by two routes is read
    /// for each of them.
    /// </summary>
    private static void Visit(Type type, string owner, string? member, string path, string route, HashSet<Type> seen, Walk w)
    {
        var t = Bare(type);
        var where = member is null ? owner : $"{owner}.{member}";
        void Flag(string property, string why) => w.Found.Add(new Finding(route, path, where, property, why));

        if (IsScalar(t)) return;
        // byte[] is an array of scalars that is a file's bytes; Type is nothing an answer should carry.
        if (t == typeof(byte[]) || t == typeof(Type))
        {
            Flag($"(opaque {Pretty(t)})", $"a {Pretty(t)} cannot be read for what it holds");
            return;
        }
        if (t.IsArray) { Visit(t.GetElementType()!, owner, member, path + "[]", route, seen, w); return; }

        if (DictionaryTypes(t) is [var key, var value])
        {
            // A map is a value per key: per chat, per room, per person.
            Flag($"(map of {Pretty(key)} to {Pretty(value)})", "a map answers a value per key: per chat, room or person");
            Visit(key, owner, member, path + "[key]", route, seen, w);
            Visit(value, owner, member, path + "[value]", route, seen, w);
            return;
        }
        if (Elements(t) is { Length: > 0 } elements)
        {
            foreach (var e in elements) Visit(e, owner, member, path + "[]", route, seen, w);
            return;
        }
        if (!IsOurs(t))
        {
            // object, JsonElement, JsonNode, IResult, ProblemDetails, KeyValuePair, a tuple (it loses its element names), Lazy, IAsyncEnumerable,
            // a non-generic IEnumerable, Hashtable: each can hold anything.
            Flag($"(opaque {Pretty(t)})", $"a {Pretty(t)} is neither a scalar nor a Meshstead type, so it cannot be read for what it holds");
            return;
        }
        if (!seen.Add(t)) return;
        w.Seen.Add(t);

        // Every subtype an answer declared as its base may be written as (System.Text.Json writes the subtype).
        foreach (var d in t.GetCustomAttributes<JsonDerivedTypeAttribute>()) Visit(d.DerivedType, owner, member, path, route, seen, w);

        // An interface's members include those of its base interfaces; a class's include the non-public ones marked [JsonInclude].
        var holders = t.IsInterface ? new[] { t }.Concat(t.GetInterfaces()).ToArray() : [t];
        foreach (var h in holders)
        {
            foreach (var p in h.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                         .Where(p => p.GetIndexParameters().Length == 0 && (p.GetMethod?.IsPublic == true || Reads(p))))
            {
                var why = BannedBecause(p.Name, p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name, p.PropertyType);
                if (why is not null) w.Found.Add(new Finding(route, $"{path}.{p.Name}", t.Name, p.Name, why));
                Visit(p.PropertyType, t.Name, p.Name, $"{path}.{p.Name}", route, seen, w);
            }
            foreach (var f in h.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(f => f.IsPublic || Reads(f)))
            {
                var why = BannedBecause(f.Name, f.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name, f.FieldType);
                if (why is not null) w.Found.Add(new Finding(route, $"{path}.{f.Name}", t.Name, f.Name, why));
                Visit(f.FieldType, t.Name, f.Name, $"{path}.{f.Name}", route, seen, w);
            }
        }
    }

    private static Type Unwrapped(Type t) =>
        t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Task<>) || t.GetGenericTypeDefinition() == typeof(ValueTask<>))
            ? t.GetGenericArguments()[0]
            : t;

    private static bool IsSideEffect(Type t) =>
        typeof(OutgoingMessages).IsAssignableFrom(t) || typeof(IMartenOp).IsAssignableFrom(t)
        || (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IStorageAction<>))
        || t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IStorageAction<>));

    /// <summary>
    /// What the endpoint answers with: the method's return type through <c>Task</c>, and for a tuple its first element (Wolverine's
    /// response; the rest are cascaded), unless that is a side effect. Null when it answers nothing: void, <c>[EmptyResponse]</c>, or a
    /// side effect only.
    /// </summary>
    private static Type? AnswerType(MethodInfo m)
    {
        if (m.GetCustomAttribute<EmptyResponseAttribute>() is not null) return null;
        var t = Unwrapped(m.ReturnType);
        if (t == typeof(void) || t == typeof(Task) || t == typeof(ValueTask)) return null;
        if (t.IsValueType && typeof(ITuple).IsAssignableFrom(t)) t = t.GetGenericArguments()[0];
        return IsSideEffect(t) ? null : t;
    }

    /// <summary>The view an IResult endpoint listed in <see cref="ResultAnswers"/> answers with, or null.</summary>
    private static Type? BodyOf(AdminEndpoint e) => ResultAnswers.FirstOrDefault(r => r.Endpoint == e.Type && r.Method == e.Method.Name).Body;

    /// <summary>The names found in the answers of <paramref name="endpoints"/>. An IResult is walked as the view type it is listed with, and not at all when it is listed with none.</summary>
    private static Walk Walked(IEnumerable<AdminEndpoint> endpoints)
    {
        var w = new Walk();
        foreach (var e in endpoints)
        {
            if (AnswerType(e.Method) is not { } answer) continue;
            if (typeof(IResult).IsAssignableFrom(answer))
            {
                if (BodyOf(e) is { } body) Visit(body, e.Name, null, Pretty(body), e.Route, [], w);
                continue;
            }
            Visit(answer, e.Name, null, Pretty(answer), e.Route, [], w);
        }
        return w;
    }

    private static List<AdminEndpoint> ReturningIResult(IEnumerable<AdminEndpoint> endpoints) => endpoints
        .Where(e => AnswerType(e.Method) is { } a && typeof(IResult).IsAssignableFrom(a)).ToList();

    /// <summary>
    /// The findings that no entry of <paramref name="allowed"/> covers on the route they came from, and the (entry, route) pairs that
    /// match no finding: both lists as one line each, naming the route and the field path.
    /// </summary>
    private static (List<string> Unlisted, List<string> Stale) Judge(IReadOnlyCollection<Finding> found, IEnumerable<Allowance> allowed)
    {
        var allowances = allowed.ToList();
        var unlisted = found
            .Where(f => !allowances.Any(a => a.Type == f.Type && a.Property == f.Property && a.Routes.Contains(f.Route)))
            .Select(f => f.Describe()).Distinct().Order(StringComparer.Ordinal).ToList();
        var stale = allowances
            .SelectMany(a => a.Routes.Select(r => (a, r)))
            .Where(x => !found.Any(f => f.Type == x.a.Type && f.Property == x.a.Property && f.Route == x.r))
            .Select(x => $"{x.r}: {x.a.Type}.{x.a.Property}").Order(StringComparer.Ordinal).ToList();
        return (unlisted, stale);
    }

    // ---- the shapes the rule must catch, and the ones it must pass. Not in the app: the rule reads them as types. ----

    public sealed record NestedContent(Guid Id, string? Reason);
    public sealed record Quiet(Guid Id, int Calls, string Schedule, string OwnerName, NestedContent? Last);
    public sealed record WireRenamed([property: JsonPropertyName("title")] string Value);
    public sealed record PerChat(Guid Id, int MessageCount, Guid LastTurnId);
    public sealed record Clean(Guid Id, string Agent, long TokensToday, DateTimeOffset At);
    public sealed record SideMessage(string Text);
    public sealed record SharedName(Guid Id, string Name);

    public static class BannedFixture
    {
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/nested")] public static Task<IReadOnlyList<Quiet>> Nested() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/wire")] public static WireRenamed Wire() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/per-chat")] public static Task<(PerChat, SideMessage)> Chatty() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/map")] public static Dictionary<Guid, Clean> Map() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/untyped")] public static object Untyped() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/array")] public static NestedContent[] Arr() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/shared")] public static IReadOnlyList<SharedName> Shared() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/shared-again")] public static IReadOnlyList<SharedName> SharedAgain() => throw new NotSupportedException();
    }

    [Authorize(Policy = Policies.Admin)]
    public static class ClassLevelFixture
    {
        [WolverinePost("/fixture/admin/class-level")] public static Clean Post() => throw new NotSupportedException();
    }

    public static class PassFixture
    {
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/quiet")] public static IReadOnlyList<Clean> Get() => throw new NotSupportedException();
        // The body is the first element of a tuple; the second is a cascaded message and is not an answer.
        [Authorize(Policy = Policies.Admin), WolverinePost("/fixture/admin/tuple")] public static (Clean, SideMessage, OutgoingMessages) Post() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverinePut("/fixture/admin/empty"), EmptyResponse] public static (SideMessage, OutgoingMessages) Put() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverineDelete("/fixture/admin/void")] public static void Delete() => throw new NotSupportedException();
        [WolverineGet("/fixture/not-admin")] public static NestedContent Member() => throw new NotSupportedException();
        [Authorize(Policy = Policies.Admin), WolverineGet("/fixture/admin/result")] public static IResult Result() => throw new NotSupportedException();
        // Not an endpoint: Wolverine does not route a method with no [Wolverine*] attribute, so it is not an answer.
        [Authorize(Policy = Policies.Admin)] public static Clean Helper() => throw new NotSupportedException();
    }

    // Probe members: one banned shape each, read by FindingsIn. The first block is what a rename of the same content looks like.
    public sealed record PJobName(Guid Id, string JobName);
    public sealed record PLastError(Guid Id, string? LastError);
    public sealed record POutput(Guid Id, string? Output);
    public sealed record PPauseReason(Guid Id, string? PauseReason);
    public sealed record PErrorMessage(Guid Id, string ErrorMessage);
    public sealed record PSummary(Guid Id, string Summary);
    public sealed record PDescription(Guid Id, string Description);
    public sealed record PDetails(Guid Id, string Details);
    public sealed record PPrompt(Guid Id, string Prompt);
    public sealed record PMsg(Guid Id, string Msg);
    public sealed record PMessage(Guid Id, string Message);
    public sealed record PTitles(Guid Id, List<string> Titles);
    public sealed record PNames(Guid Id, string[] Names);
    public sealed record PInstructions(Guid Id, string Instructions);
    public sealed record PThreadTitle(Guid Id, string ThreadTitle);
    public sealed record PRoomName(Guid Id, string RoomName);
    public sealed record PInstructionLength(Guid Id, int InstructionLength);
    public sealed record PWirePauseReason(Guid Id, [property: JsonPropertyName("pause_reason")] string? Code);
    public sealed record PFailure(Guid Id, string? Failure);
    public sealed record PConversationId(Guid Id, Guid ConversationId);
    public sealed record PThreadKey(Guid Id, Guid ThreadKey);
    public sealed record PThread_Id(Guid Id, Guid Thread_Id);
    public sealed record PWireThreadId(Guid Id, [property: JsonPropertyName("thread_id")] Guid Conv);
    public sealed record PGuidThread(Guid Id, Guid Thread);
    public sealed record PGuidChat(Guid Id, Guid? Chat);
    public sealed record PMessageIds(Guid Id, List<Guid> MessageIds);
    public sealed record PRunIdText(Guid Id, string RunId);
    public sealed record PMessagesCount(Guid Id, int MessagesCount);
    public sealed record PChatsTotal(Guid Id, long ChatsTotal);
    public sealed record PMsgCount(Guid Id, int MsgCount);
    public sealed record PFloatChats(Guid Id, float Chats);
    public sealed record PDoubleTurns(Guid Id, double TurnsPerDay);
    public sealed record PDecimalThreads(Guid Id, decimal ThreadAverage);
    public sealed record PChatCountPerRoom(Guid Id, int ChatCountPerRoom);
    public sealed record PLastResult(Guid Id, string? LastResult);
    public sealed record PStdout(Guid Id, string? Stdout);
    public sealed record PLogs(Guid Id, string? Logs);
    public sealed record PResponse(Guid Id, string? Response);
    public sealed record PCommand(Guid Id, string? Command);
    public sealed record PFile(Guid Id, string? File);
    public sealed record PFilename(Guid Id, string? Filename);
    public sealed record PTitleHtml(Guid Id, string? TitleHtml);
    public sealed record PErrorInfo(Guid Id, string? ErrorInfo);
    public sealed record PTitle2(Guid Id, string? Title2);
    public sealed record PSummaries(Guid Id, List<string> Summaries);
    public sealed record PHtmlTitle(Guid Id, string? HTMLTitle);
    public sealed record PJsonArray(Guid Id, System.Text.Json.Nodes.JsonArray Stuff);
    public sealed record PJsonValue(Guid Id, System.Text.Json.Nodes.JsonValue Stuff);
    public sealed record PJsonNode(Guid Id, System.Text.Json.Nodes.JsonNode? Stuff);
    public sealed record PJsonElement(Guid Id, System.Text.Json.JsonElement Stuff);
    public sealed record PObject(Guid Id, object Stuff);
    public sealed record PEnumerable(Guid Id, IEnumerable Stuff);
    public sealed record PHashtable(Guid Id, Hashtable Stuff);
    public sealed record PKeyValue(Guid Id, KeyValuePair<string, Clean> Stuff);
    public sealed record PRefTuple(Guid Id, Tuple<Clean, int> Stuff);
    public sealed record PLazy(Guid Id, Lazy<Clean> Stuff);
    public sealed record PAsyncList(Guid Id, IAsyncEnumerable<Clean> Stuff);
    public sealed record PProblem(Guid Id, Microsoft.AspNetCore.Mvc.ProblemDetails Stuff);
    public sealed record PBytes(Guid Id, byte[] Stuff);
    public sealed record PDictStrings(Guid Id, Dictionary<string, string> Stuff);
    public sealed record PDictGuidCount(Guid Id, Dictionary<Guid, int> Stuff);
    public readonly record struct RoomKey(Guid Value);
    public sealed record PDictStrongKey(Guid Id, IReadOnlyDictionary<RoomKey, int> Stuff);
    public interface ITitled { string Title { get; } }
    public interface IDerivedTitled : ITitled { }
    public sealed record PInterface(Guid Id, ITitled Stuff);
    public sealed record PInterfaceBase(Guid Id, IDerivedTitled Stuff);
    [JsonDerivedType(typeof(PolyTitled), "t")]
    public abstract record PolyBase(Guid Id);
    public sealed record PolyTitled(Guid Id, string Title) : PolyBase(Id);
    public sealed record PPoly(Guid Id, PolyBase Stuff);
    public sealed class QuietRows : List<NestedContent> { }
    public sealed record PCustomCollection(Guid Id, QuietRows Stuff);
    public sealed record PPrivateInclude(Guid Id) { [JsonInclude] internal string Title { get; init; } = ""; }

    // Probe members that pass: neutral names, scalars, and the words that sit beside a content word without being one.
    public sealed record PPass(
        Guid Id, Guid Owner, Guid RoomId, Guid PersonId, Guid CallId, Guid? Subject, string Agent, string Schedule, string State, string TimeZone, int Calls, int Replies,
        int Returns, long TokensToday, long OutputTokens, int ErrorCount, int ResultCount, int LogCount, bool HasFile, int Runs, bool Running, bool HasMessages, DateTimeOffset LastMessageAt,
        DateTimeOffset? LastRunAt, TimeSpan Late, Uri? Home, Clean? Nested, List<Clean> Rows);

    private static List<Finding> FindingsIn(Type answer)
    {
        var w = new Walk();
        Visit(answer, "Probe", null, Pretty(answer), "GET /probe", [], w);
        return w.Found;
    }

    // ---- the tests ----

    [Fact]
    public void the_endpoints_read_are_the_admin_rows_of_the_audience_table()
    {
        // Vacuity: reflection finds the admin endpoints, and they are the admin rows of EndpointAuthorizationTests.Audiences, route
        // for route. Zero found, or one fewer than the table, fails; there is no count to lower when a route goes.
        var endpoints = AdminEndpoints(WebTypes);
        endpoints.Select(e => e.Route).ShouldContain(ControlRoute, "reflection no longer finds the admin endpoints: the guard would read nothing");
        endpoints.GroupBy(e => e.Route).Where(g => g.Count() > 1).Select(g => g.Key).ShouldBeEmpty("a route is declared by more than one method");

        // The table is a private static of a test class in this same assembly; read by name, so that a rename fails loudly here.
        var field = typeof(EndpointAuthorizationTests).GetField("Audiences", BindingFlags.NonPublic | BindingFlags.Static);
        field.ShouldNotBeNull("EndpointAuthorizationTests.Audiences was renamed or moved: point this lookup at it");
        var table = ((IEnumerable)field.GetValue(null)!).Cast<object>()
            .Select(kv => (Route: (string)kv.GetType().GetProperty("Key")!.GetValue(kv)!, Audience: kv.GetType().GetProperty("Value")!.GetValue(kv)!.ToString()))
            .Where(r => r.Audience == nameof(EndpointAuthorizationTests.Audience.AdminPolicy)).Select(r => r.Route).ToHashSet();
        table.ShouldContain(ControlRoute, "control: the table's admin rows are found");

        endpoints.Select(e => e.Route).Except(table).Order(StringComparer.Ordinal).ShouldBeEmpty(
            "these methods carry the admin policy but have no AdminPolicy row in EndpointAuthorizationTests.Audiences");
        table.Except(endpoints.Select(e => e.Route)).Order(StringComparer.Ordinal).ShouldBeEmpty(
            "these AdminPolicy rows have no method that reflection finds (a policy set some other way, or a method that moved)");
    }

    [Fact]
    public void no_admin_answer_carries_a_title_text_a_jobs_content_or_a_per_chat_count()
    {
        var walk = Walked(AdminEndpoints(WebTypes));

        // Control: the walk reaches nested types, through lists, Task and nullable values, so a field added there is read.
        walk.Seen.Select(t => t.Name).ShouldContain(nameof(AdminJobRow), "control: the job table's row is walked");
        walk.Seen.Select(t => t.Name).ShouldContain(nameof(AdminJobLast), "control: a nested type is walked");
        walk.Seen.Select(t => t.Name).ShouldContain(nameof(AdminThreadRow), "control: the chat list's row is walked");
        walk.Seen.Select(t => t.Name).ShouldContain(nameof(ThreadDeletionTotal), "control: the deleted-chats total is walked");
        walk.Seen.Select(t => t.Name).ShouldContain(nameof(PlatformPromptView), "control: an IResult endpoint's listed view is walked");

        var (unlisted, stale) = Judge(walk.Found, Allowed);
        unlisted.ShouldBeEmpty("an admin answer carries a field invariant 8 or decision 5 bars (route: field path: why). Remove it from the answer; list it in Allowed, on that route only, with a reason a reviewer accepts:\n");
        stale.ShouldBeEmpty("these allowlist entries match nothing on the route they list any more (route: type.property); take them off the list:\n");
    }

    [Fact]
    public void every_allowlist_entry_says_why_names_its_routes_and_is_listed_once()
    {
        Allowed.Select(a => (a.Type, a.Property)).Distinct().Count().ShouldBe(Allowed.Length, "control: each entry is listed once");
        Allowed.Where(a => a.Reason.Trim().Length < 25 || string.IsNullOrWhiteSpace(a.Type) || string.IsNullOrWhiteSpace(a.Property))
            .Select(a => $"{a.Type}.{a.Property}").ShouldBeEmpty("an entry needs a stated reason, in a sentence");
        Allowed.Where(a => a.Routes.Length == 0 || a.Routes.Distinct().Count() != a.Routes.Length)
            .Select(a => $"{a.Type}.{a.Property}").ShouldBeEmpty("an entry names the routes that reach it, each once");
        ResultAnswers.Where(a => a.Why.Trim().Length < 25).Select(a => $"{a.Endpoint.Name}.{a.Method}").ShouldBeEmpty("an IResult entry needs a stated reason");
    }

    [Fact]
    public void the_admin_endpoints_that_answer_an_iresult_are_these_and_each_is_pinned_by_a_test()
    {
        // Control: the finder sees an IResult method, a tuple and a void; the listed ones are found in the app.
        ReturningIResult(AdminEndpoints([typeof(PassFixture)])).Select(e => e.Name).ShouldBe([$"{nameof(PassFixture)}.{nameof(PassFixture.Result)}"]);

        var found = ReturningIResult(AdminEndpoints(WebTypes));
        found.Where(e => !ResultAnswers.Any(r => r.Endpoint == e.Type && r.Method == e.Method.Name)).Select(e => e.Name).ToList()
            .ShouldBeEmpty("these admin endpoints answer an IResult, which this guard cannot walk: return a resource, or list them here with the test that pins the body:\n");
        ResultAnswers.Where(r => !found.Any(e => e.Type == r.Endpoint && e.Method.Name == r.Method)).Select(r => $"{r.Endpoint.Name}.{r.Method}").ToList()
            .ShouldBeEmpty("these listed methods no longer answer an IResult (or are no longer admin endpoints); take them off the list:\n");

        // The pinning tests are looked up in this assembly, the one that reflects: a test in another assembly would not be found.
        foreach (var (endpoint, method, _, pinnedIn, pinnedBy, _) in ResultAnswers)
        {
            pinnedIn.Assembly.ShouldBe(typeof(AdminAnswerTests).Assembly, $"{endpoint.Name}.{method} is pinned by a test of another assembly");
            var test = pinnedIn.GetMethod(pinnedBy, BindingFlags.Public | BindingFlags.Instance);
            test.ShouldNotBeNull($"{pinnedIn.Name}.{pinnedBy} does not exist");
            test.GetCustomAttributes<FactAttribute>().ShouldNotBeEmpty($"{pinnedIn.Name}.{pinnedBy} is not a [Fact]");
        }

        // A listed view is walked: a banned field added to it fails the answer test.
        var walked = Walked(AdminEndpoints(WebTypes));
        foreach (var r in ResultAnswers.Where(r => r.Body is not null))
            walked.Seen.ShouldContain(r.Body!, $"{r.Endpoint.Name}.{r.Method}'s listed view {r.Body!.Name} is not walked");
    }

    [Fact]
    public void the_rule_catches_the_shapes_it_names_and_passes_the_ones_it_allows()
    {
        // Control for the walker itself, on fixture types the app does not have: if this fails the rule above reads nothing.
        var endpoints = AdminEndpoints([typeof(BannedFixture), typeof(ClassLevelFixture), typeof(PassFixture)]);
        endpoints.Select(e => e.Name).ShouldBe(
            ["BannedFixture.Nested", "BannedFixture.Wire", "BannedFixture.Chatty", "BannedFixture.Map", "BannedFixture.Untyped", "BannedFixture.Arr",
             "BannedFixture.Shared", "BannedFixture.SharedAgain",
             "ClassLevelFixture.Post",
             "PassFixture.Get", "PassFixture.Post", "PassFixture.Put", "PassFixture.Delete", "PassFixture.Result"],
            ignoreOrder: true, "the finder reads a method's policy, a class's policy and skips a method with no HTTP attribute or no policy");
        endpoints.Select(e => e.Route).ShouldContain("GET /fixture/admin/nested");
        endpoints.Select(e => e.Route).ShouldContain("POST /fixture/admin/class-level");

        NamesFound(endpoints, "BannedFixture.Nested").ShouldBe(["NestedContent.Reason", "Quiet.OwnerName"], ignoreOrder: true,
            "a banned name in a type nested in a list in a Task is found, and so is OwnerName (a name); Schedule and Calls are not (the schedule in words is an operating fact)");
        NamesFound(endpoints, "BannedFixture.Wire").ShouldBe(["WireRenamed.Value"], "a property renamed on the wire to a banned name is found, though its C# name (Value) is not banned");
        NamesFound(endpoints, "BannedFixture.Chatty").ShouldBe(["PerChat.MessageCount", "PerChat.LastTurnId"], ignoreOrder: true,
            "a per-chat count and a turn id are found; the cascaded message after the first element is not an answer");
        NamesFound(endpoints, "BannedFixture.Map").ShouldBe(["BannedFixture.Map.(map of Guid to Clean)"], "a map is a value per key");
        NamesFound(endpoints, "BannedFixture.Untyped").ShouldBe(["BannedFixture.Untyped.(opaque Object)"], "an answer typed as object hides its content");
        NamesFound(endpoints, "BannedFixture.Arr").ShouldBe(["NestedContent.Reason"], "an array's element type is walked");
        NamesFound(endpoints, "ClassLevelFixture.Post").ShouldBeEmpty("a clean answer on a class-level policy passes");
        foreach (var passes in new[] { "PassFixture.Get", "PassFixture.Post", "PassFixture.Put", "PassFixture.Delete" })
            NamesFound(endpoints, passes).ShouldBeEmpty($"{passes} carries nothing banned: Calls, tuple side effects, [EmptyResponse] and void pass");
        NamesFound(endpoints, "PassFixture.Result").ShouldBeEmpty("an IResult listed with no view is not walked (it is listed by name)");

        // Every finding names its route and its field path.
        var reason = Walked(endpoints.Where(e => e.Name == "BannedFixture.Nested")).Found.Single(f => f.Property == "Reason");
        reason.Route.ShouldBe("GET /fixture/admin/nested");
        reason.Path.ShouldBe("IReadOnlyList<Quiet>[].Last.Reason");
        reason.Describe().ShouldStartWith("GET /fixture/admin/nested: IReadOnlyList<Quiet>[].Last.Reason: ");
    }

    [Fact]
    public void a_member_is_found_by_the_words_in_its_name_and_not_by_the_whole_name()
    {
        // A rename of the same content, an id or a count under a neutral-looking name is found; the words beside a content word are not.
        var caught = new Dictionary<Type, string>
        {
            [typeof(PJobName)] = "JobName", [typeof(PLastError)] = "LastError", [typeof(POutput)] = "Output", [typeof(PPauseReason)] = "PauseReason",
            [typeof(PErrorMessage)] = "ErrorMessage", [typeof(PSummary)] = "Summary", [typeof(PDescription)] = "Description", [typeof(PDetails)] = "Details",
            [typeof(PPrompt)] = "Prompt", [typeof(PMsg)] = "Msg", [typeof(PMessage)] = "Message", [typeof(PTitles)] = "Titles", [typeof(PNames)] = "Names",
            [typeof(PInstructions)] = "Instructions", [typeof(PThreadTitle)] = "ThreadTitle", [typeof(PRoomName)] = "RoomName",
            [typeof(PInstructionLength)] = "InstructionLength", [typeof(PWirePauseReason)] = "Code", [typeof(PFailure)] = "Failure",
            [typeof(PConversationId)] = "ConversationId", [typeof(PThreadKey)] = "ThreadKey", [typeof(PThread_Id)] = "Thread_Id", [typeof(PWireThreadId)] = "Conv",
            [typeof(PGuidThread)] = "Thread", [typeof(PGuidChat)] = "Chat", [typeof(PMessageIds)] = "MessageIds", [typeof(PRunIdText)] = "RunId",
            [typeof(PMessagesCount)] = "MessagesCount", [typeof(PChatsTotal)] = "ChatsTotal", [typeof(PMsgCount)] = "MsgCount", [typeof(PFloatChats)] = "Chats",
            [typeof(PDoubleTurns)] = "TurnsPerDay", [typeof(PDecimalThreads)] = "ThreadAverage", [typeof(PChatCountPerRoom)] = "ChatCountPerRoom",
            [typeof(PPrivateInclude)] = "Title",
            [typeof(PInterface)] = "Title", [typeof(PInterfaceBase)] = "Title", [typeof(PPoly)] = "Title",
            [typeof(PCustomCollection)] = "Reason",
            [typeof(PLastResult)] = "LastResult", [typeof(PStdout)] = "Stdout", [typeof(PLogs)] = "Logs", [typeof(PResponse)] = "Response",
            [typeof(PCommand)] = "Command", [typeof(PFile)] = "File", [typeof(PFilename)] = "Filename", [typeof(PTitleHtml)] = "TitleHtml",
            [typeof(PErrorInfo)] = "ErrorInfo", [typeof(PTitle2)] = "Title2", [typeof(PSummaries)] = "Summaries",
            [typeof(PHtmlTitle)] = "HTMLTitle", // read as html + title only because an acronym splits from the word after it
        };
        var missed = caught.Where(c => !FindingsIn(c.Key).Any(f => f.Property == c.Value)).Select(c => $"{c.Key.Name} ({c.Value})").ToList();
        missed.ShouldBeEmpty("the rule passes names it must catch:\n");

        FindingsIn(typeof(PPass)).Select(f => f.Property).ShouldBeEmpty(
            "OutputTokens, ErrorCount, ResultCount, HasFile, Runs, HasMessages, LastMessageAt, RoomId, CallId, Subject, Schedule and the like are operating facts and pass: only a member that can hold text is read for a content word");

        // A wire name is read on its own: the C# names of the three wire probes are not banned, so only the wire name can trip them.
        BannedBecause("Value", null, typeof(string)).ShouldBeNull();
        BannedBecause("Code", null, typeof(string)).ShouldBeNull();
        BannedBecause("Conv", null, typeof(Guid)).ShouldBeNull();
        BannedBecause("Value", "title", typeof(string)).ShouldNotBeNull();
        BannedBecause("Code", "pause_reason", typeof(string)).ShouldNotBeNull();
        BannedBecause("Conv", "thread_id", typeof(Guid)).ShouldNotBeNull();
    }

    [Fact]
    public void a_leaf_that_is_not_a_scalar_or_a_meshstead_type_is_opaque_and_a_dictionary_is_flagged()
    {
        // Anything that can hold anything is read as opaque; every dictionary is a value per key.
        var opaque = new[]
        {
            typeof(PJsonArray), typeof(PJsonValue), typeof(PJsonNode), typeof(PJsonElement), typeof(PObject), typeof(PEnumerable), typeof(PHashtable),
            typeof(PKeyValue), typeof(PRefTuple), typeof(PLazy), typeof(PAsyncList), typeof(PProblem), typeof(PBytes),
        };
        opaque.Where(t => !FindingsIn(t).Any(f => f.Property.StartsWith("(opaque ", StringComparison.Ordinal))).Select(t => t.Name).ToList()
            .ShouldBeEmpty("an opaque leaf passes:\n");

        new[] { typeof(PDictStrings), typeof(PDictGuidCount), typeof(PDictStrongKey) }
            .Where(t => !FindingsIn(t).Any(f => f.Property.StartsWith("(map of ", StringComparison.Ordinal))).Select(t => t.Name).ToList()
            .ShouldBeEmpty("a dictionary passes:\n");

        // The scalars and the Meshstead types a walk may end on do not read as opaque.
        FindingsIn(typeof(Clean)).ShouldBeEmpty("Guid, string, long and DateTimeOffset are scalars");
        FindingsIn(typeof(PPass)).Where(f => f.Property.StartsWith('(')).ShouldBeEmpty("a Uri, TimeSpan, nullable and list of Meshstead rows are not opaque");
    }

    [Fact]
    public void an_allowlist_entry_covers_only_the_routes_it_names()
    {
        // Two routes answer the same type with a banned name. The entry lists one route, so the other is unlisted, and the failure names
        // the route and the field path. An entry listing a route that does not answer it is stale.
        var endpoints = AdminEndpoints([typeof(BannedFixture)]).Where(e => e.Name is "BannedFixture.Shared" or "BannedFixture.SharedAgain").ToList();
        var found = Walked(endpoints).Found;
        found.Select(f => $"{f.Route} {f.Type}.{f.Property}").Order(StringComparer.Ordinal).ToList().ShouldBe(
            ["GET /fixture/admin/shared SharedName.Name", "GET /fixture/admin/shared-again SharedName.Name"], "the same type is read once for each route that answers it");

        var oneRoute = new Allowance("SharedName", "Name", ["GET /fixture/admin/shared"], "A fixture entry that names one of the two routes.");
        var (unlisted, stale) = Judge(found, [oneRoute]);
        unlisted.ShouldHaveSingleItem().ShouldStartWith("GET /fixture/admin/shared-again: IReadOnlyList<SharedName>[].Name: ");
        stale.ShouldBeEmpty();

        var bothRoutes = new Allowance("SharedName", "Name", ["GET /fixture/admin/shared", "GET /fixture/admin/shared-again"], "A fixture entry that names both routes.");
        Judge(found, [bothRoutes]).Unlisted.ShouldBeEmpty();

        var wrongRoute = new Allowance("SharedName", "Name", ["GET /fixture/admin/shared", "GET /fixture/admin/shared-again", "GET /fixture/admin/gone"], "A fixture entry that names a route that no longer answers it.");
        Judge(found, [wrongRoute]).Stale.ShouldBe(["GET /fixture/admin/gone: SharedName.Name"]);
    }

    /// <summary>The "Type.Property" names found in the answer of the one fixture endpoint called <paramref name="endpoint"/> (or its "where", for an opaque or keyed answer).</summary>
    private static List<string> NamesFound(IEnumerable<AdminEndpoint> endpoints, string endpoint) =>
        Walked(endpoints.Where(e => e.Name == endpoint)).Found.Select(f => $"{f.Type}.{f.Property}").ToList();
}
