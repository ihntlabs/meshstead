using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// What the list tools share: reading their arguments, and the words they answer with. Every result is scoped to
/// one list's own scope, or to the turn's home scope when it shows no list; a result never mixes scopes. No list tool
/// takes an argument that names a person or a scope, and any argument a tool does not know is ignored.
/// </summary>
public static class ListTools
{
    public const string Read = "list_read";
    public const string Add = "list_add";
    public const string Done = "list_done";
    public const string Clear = "list_clear";

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    internal const string NameAndItemsSchema =
        """{"type":"object","properties":{"name":{"type":"string","maxLength":100,"description":"The list's name, such as Shopping."},"items":{"type":"array","maxItems":50,"items":{"type":"string","maxLength":500}}},"required":["name","items"]}""";

    internal const string NameSchema =
        """{"type":"object","properties":{"name":{"type":"string","maxLength":100,"description":"The list's name, such as Shopping."}},"required":["name"]}""";

    internal const string OptionalNameSchema =
        """{"type":"object","properties":{"name":{"type":"string","maxLength":100,"description":"The list's name. Leave it out to read this conversation's own lists."}}}""";

    /// <summary>
    /// The approval reason for changing a list that is not this conversation's own: from a private conversation (the
    /// home scope is a person's), or from a room (the list belongs to another room).
    /// </summary>
    public static string SharedReason(string name, TurnContext ctx) => ListStore.HomeScope(ctx).Kind == ScopeKind.Person
        ? $"This changes “{name}”, a list other people can see, from a private conversation."
        : $"This changes “{name}”, a list that belongs to another room.";

    /// <summary>
    /// The need to change <paramref name="list"/>, a list that is not this conversation's own (<see cref="SharedReason"/>). It may
    /// be always allowed for that one list, by its id; it is not offered for the turn. The label is fixed words and the list's
    /// stored name, never what the call asked for.
    /// </summary>
    internal static ApprovalNeed SharedNeed(SharedList list, TurnContext ctx, Scope target) => new(SharedReason(list.Name, ctx), target)
    {
        StandingKey = "list:" + list.Id,
        StandingLabel = $"Change the list “{list.Name}”",
    };

    /// <summary>The approval reason for deleting a list.</summary>
    public static string ClearReason(string name) => $"This deletes “{name}” and everything on it. It can't be undone.";

    /// <summary>What "allow for this turn" covers on a list's delete card: that list (by its stored name), again.</summary>
    public static string ClearTurnLabel(string name) => $"Delete a list named “{name}” again, for the rest of this reply";

    /// <summary>What a list written with no guest listening reads as while a guest is.</summary>
    public const string GuestText = "This list was written when no guest was in the room, so it can't be used while a guest is here.";

    /// <summary>
    /// Declines a change to a list a guest's presence keeps closed, before any card is asked for. The write checks again
    /// on the list as it loads it.
    /// </summary>
    internal static ApprovalNeed? GuestRefusal(ListStore store, SharedList? list) =>
        list is not null && store.GuestBlocked(list) ? ApprovalNeed.Fails(GuestText) : null;

    internal static ListStore Store(IServiceProvider services) => services.GetRequiredService<ListStore>();

    internal static Visibility Home(TurnContext ctx) => Visibility.Of(ListStore.HomeScope(ctx));
    internal static Visibility Of(SharedList list) => ListStore.VisibilityOf(list);

    /// <summary>The arguments of a call, or the message a failed result gives when they won't do.</summary>
    internal sealed record Arguments(string? Name, IReadOnlyList<string> Items);

    /// <summary>
    /// Reads <c>name</c> and (when <paramref name="needItems"/>) <c>items</c>, applying the limits. A blank name is
    /// no name. Every other property is ignored.
    /// </summary>
    internal static bool TryRead(string json, bool needName, bool needItems, out Arguments args, out string error)
    {
        args = new Arguments(null, []);
        error = "";
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "The arguments were not valid JSON.";
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "The arguments were not a JSON object.";
            return false;
        }

        string? name = null;
        if (root.TryGetProperty("name", out var n) && n.ValueKind != JsonValueKind.Null)
        {
            if (n.ValueKind != JsonValueKind.String)
            {
                error = "\"name\" must be text.";
                return false;
            }
            name = string.IsNullOrWhiteSpace(n.GetString()) ? null : n.GetString()!.Trim();
        }
        if (name is null && needName)
        {
            error = "Say which list: \"name\" is required.";
            return false;
        }
        if (name is not null && name.Length > ListStore.MaxNameChars)
        {
            error = $"A list name can be at most {ListStore.MaxNameChars} characters.";
            return false;
        }

        var items = new List<string>();
        if (needItems)
        {
            if (!root.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                error = "Give the items as a list of text in \"items\".";
                return false;
            }
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.String)
                {
                    error = "Give the items as a list of text in \"items\".";
                    return false;
                }
                var text = e.GetString()!.Trim();
                if (text.Length == 0)
                {
                    error = "An item can't be blank.";
                    return false;
                }
                if (text.Length > ListStore.MaxItemChars)
                {
                    error = $"An item can be at most {ListStore.MaxItemChars} characters.";
                    return false;
                }
                items.Add(text);
            }
            if (items.Count == 0)
            {
                error = "Give at least one item in \"items\".";
                return false;
            }
            if (items.Count > ListStore.MaxItemsPerCall)
            {
                error = $"At most {ListStore.MaxItemsPerCall} items can be added or marked done in one call.";
                return false;
            }
        }

        args = new Arguments(name, items);
        return true;
    }

    /// <summary>A list and its items, as a result shows it.</summary>
    internal static string Show(SharedList list)
    {
        if (list.Items.Count == 0) return $"“{list.Name}” is empty.";
        var done = list.Items.Count(i => i.Done);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"“{list.Name}” ({Count(list.Items.Count, "item")}");
        if (done > 0) sb.Append(CultureInfo.InvariantCulture, $", {done} done");
        sb.Append("):");
        foreach (var item in list.Items)
            sb.Append("\n- ").Append(item.Text).Append(item.Done ? " (done)" : "");
        return sb.ToString();
    }

    internal static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n.ToString(CultureInfo.InvariantCulture)} {noun}s";

    internal static string NotFound(string name) => $"There is no list called “{name}”.";

    internal static string Unclear(string name, int count) =>
        $"There are {count} lists called “{name}” that everyone here can see, and none of them belongs to this conversation, "
        + "so it isn't clear which one is meant. Ask from the conversation the list belongs to.";

    internal static string ChangedText(string name) => $"“{name}” changed while this call was being checked. Ask again.";

    /// <summary>The failed result for a write that did not happen, scoped as narrowly as what it says.</summary>
    internal static ToolResult Failed(ListChange change, string name, TurnContext ctx) => change.Kind switch
    {
        ListChangeKind.NotFound => ToolResult.Fail(NotFound(name), Home(ctx)),
        ListChangeKind.Unclear => ToolResult.Fail(Unclear(name, change.SameName), Home(ctx)),
        ListChangeKind.Changed => ToolResult.Fail(ChangedText(name), Home(ctx)),
        ListChangeKind.NotHere => ToolResult.Fail("This conversation can't keep lists: not everyone in it may see them.", Home(ctx)),
        ListChangeKind.Busy => ToolResult.Fail($"“{name}” was being changed by someone else at the same moment. Try again.", Home(ctx)),
        ListChangeKind.GuestBlocked => ToolResult.Fail(GuestText, Home(ctx)),
        _ => throw new InvalidOperationException($"Not a failure: {change.Kind}."),
    };
}

/// <summary>
/// <c>list_read</c>: with a name, that one list (the result is scoped to the list's own scope); without one, this
/// conversation's own lists (scoped to the home scope) and how many other lists can be read by name, without naming them.
/// </summary>
public sealed class ListReadTool : ITool
{
    public ToolDefinition Definition { get; } = new(
        ListTools.Read,
        "Reads a list, such as a shopping list. Give the list's name to read that list. Leave the name out to read the lists "
        + "that belong to this conversation; the answer also says how many other lists can be read by name.",
        ListTools.OptionalNameSchema,
        ToolEffect.Read,
        ListTools.Timeout);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!ListTools.TryRead(call.ArgumentsJson, needName: false, needItems: false, out var args, out var error))
            return ToolResult.Fail(error, ListTools.Home(ctx));

        var store = ListTools.Store(services);
        if (args.Name is { } name)
        {
            var lookup = await store.FindAsync(ctx, name, ct);
            if (lookup.List is { } list)
                return store.GuestBlocked(list) ? ToolResult.Fail(ListTools.GuestText, ListTools.Of(list)) : ToolResult.Ok(ListTools.Show(list), ListTools.Of(list));
            return ToolResult.Fail(lookup.Unclear ? ListTools.Unclear(name, lookup.SameName) : ListTools.NotFound(name), ListTools.Home(ctx));
        }

        var home = ListStore.HomeScope(ctx);
        var visible = await store.VisibleAsync(ctx, ct);
        var mine = visible.Where(l => ListStore.ScopeOf(l) == home).ToList();
        var others = visible.Count - mine.Count;

        // A list a guest's presence keeps closed is not shown, nor named: only counted.
        var shown = mine.Where(l => !store.GuestBlocked(l)).ToList();
        var closed = mine.Count - shown.Count;
        var parts = new List<string>();
        if (shown.Count > 0) parts.Add(string.Join("\n\n", shown.Select(ListTools.Show)));
        else if (closed == 0) parts.Add("No lists belong to this conversation yet.");
        if (closed > 0)
            parts.Add(closed == 1 ? "1 list here can't be used while a guest is here."
                : $"{closed.ToString(CultureInfo.InvariantCulture)} lists here can't be used while a guest is here.");
        if (others > 0)
            parts.Add(others == 1 ? "1 other list can be read by name." : $"{others.ToString(CultureInfo.InvariantCulture)} other lists can be read by name.");
        // What is shown carries the tags of every list it shows.
        var tags = shown.SelectMany(l => l.Tags).ToHashSet(StringComparer.Ordinal);
        return ToolResult.Ok(string.Join("\n\n", parts), new Visibility(home, tags, new HashSet<PersonId>(), false));
    }
}

/// <summary>
/// <c>list_add</c>: adds items to a list, making it in this conversation's home scope when no visible list has the name.
/// Changing a list in any other scope needs approval, and the approval is for that list's own scope.
/// </summary>
public sealed class ListAddTool(TimeProvider clock) : ITool
{
    public ToolDefinition Definition { get; } = new(
        ListTools.Add,
        "Adds items to a list, such as a shopping list. Makes the list if there is none with that name. A list made here belongs "
        + "to this conversation: to the person, in a private conversation, or to the room.",
        ListTools.NameAndItemsSchema,
        ToolEffect.Write,
        ListTools.Timeout);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!ListTools.TryRead(call.ArgumentsJson, needName: true, needItems: true, out var args, out _)) return null;
        var store = ListTools.Store(services);
        var lookup = await store.FindAsync(ctx, args.Name!, ct);
        if (lookup.Unclear) return null;
        if (ListTools.GuestRefusal(store, lookup.List) is { } closed) return closed;

        var home = ListStore.HomeScope(ctx);
        var target = lookup.List is { } list ? ListStore.ScopeOf(list) : home;
        store.RememberChecked(call.CallId, target);
        return target == home ? null : ListTools.SharedNeed(lookup.List!, ctx, target);
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!ListTools.TryRead(call.ArgumentsJson, needName: true, needItems: true, out var args, out var error))
            return ToolResult.Fail(error, ListTools.Home(ctx));

        var store = ListTools.Store(services);
        var name = args.Name!;
        var change = await store.AddAsync(ctx, name, args.Items, store.CheckedTarget(call.CallId), clock.GetUtcNow(), ct);
        switch (change.Kind)
        {
            case ListChangeKind.Done:
                var list = change.List!;
                var text = change.Created
                    ? $"Made the list “{list.Name}” and added {ListTools.Count(args.Items.Count, "item")}."
                    : $"Added {ListTools.Count(args.Items.Count, "item")} to “{list.Name}”, which now has {ListTools.Count(list.Items.Count, "item")}.";
                return ToolResult.Ok(text, ListTools.Of(list));
            case ListChangeKind.Full:
                var full = change.List!;
                return ToolResult.Fail(
                    $"“{full.Name}” can hold at most {ListStore.MaxItemsPerList} items. It has {full.Items.Count.ToString(CultureInfo.InvariantCulture)}, "
                    + $"so {args.Items.Count.ToString(CultureInfo.InvariantCulture)} more won't fit.", ListTools.Of(full));
            default:
                return ListTools.Failed(change, name, ctx);
        }
    }
}

/// <summary>
/// <c>list_done</c>: marks items on a list done, matching their text trimmed and ignoring case. Like <c>list_add</c>,
/// changing a list in any scope but this conversation's own needs approval for that list's scope.
/// </summary>
public sealed class ListDoneTool(TimeProvider clock) : ITool
{
    public ToolDefinition Definition { get; } = new(
        ListTools.Done,
        "Marks items on a list as done (ticks them off). The items are matched by their text, ignoring case.",
        ListTools.NameAndItemsSchema,
        ToolEffect.Write,
        ListTools.Timeout);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!ListTools.TryRead(call.ArgumentsJson, needName: true, needItems: true, out var args, out _)) return null;
        var store = ListTools.Store(services);
        if ((await store.FindAsync(ctx, args.Name!, ct)).List is not { } list) return null;
        if (ListTools.GuestRefusal(store, list) is { } closed) return closed;

        var target = ListStore.ScopeOf(list);
        store.RememberChecked(call.CallId, target);
        return target == ListStore.HomeScope(ctx) ? null : ListTools.SharedNeed(list, ctx, target);
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!ListTools.TryRead(call.ArgumentsJson, needName: true, needItems: true, out var args, out var error))
            return ToolResult.Fail(error, ListTools.Home(ctx));

        var store = ListTools.Store(services);
        var name = args.Name!;
        var change = await store.MarkDoneAsync(ctx, name, args.Items, store.CheckedTarget(call.CallId), clock.GetUtcNow(), ct);
        if (change.Kind != ListChangeKind.Done) return ListTools.Failed(change, name, ctx);

        var list = change.List!;
        var parts = new List<string>();
        parts.Add(change.Marked.Count > 0
            ? $"Marked done on “{list.Name}”: {string.Join(", ", change.Marked)}."
            : $"Nothing new was marked done on “{list.Name}”.");
        if (change.Missing.Count > 0) parts.Add($"Not on the list: {string.Join(", ", change.Missing)}.");
        return ToolResult.Ok(string.Join(" ", parts), ListTools.Of(list));
    }
}

/// <summary>
/// <c>list_clear</c>: deletes a list. Always needs approval, for the list's own scope: so a person's own list is
/// approved only by that person, and a room's by the person who asked or an admin in that room.
/// </summary>
public sealed class ListClearTool : ITool
{
    public ToolDefinition Definition { get; } = new(
        ListTools.Clear,
        "Deletes a list and everything on it. It can't be undone, so it is always approved first.",
        ListTools.NameSchema,
        ToolEffect.Destructive,
        ListTools.Timeout);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        // Nothing to delete, or no telling which: declined before anyone is asked to approve it.
        if (!ListTools.TryRead(call.ArgumentsJson, needName: true, needItems: false, out var args, out var error)) return ApprovalNeed.Fails(error);
        var store = ListTools.Store(services);
        var lookup = await store.FindAsync(ctx, args.Name!, ct);
        if (lookup.List is not { } list)
            return ApprovalNeed.Fails(lookup.Unclear ? ListTools.Unclear(args.Name!, lookup.SameName) : ListTools.NotFound(args.Name!));
        if (ListTools.GuestRefusal(store, list) is { } closed) return closed;

        var target = ListStore.ScopeOf(list);
        store.RememberChecked(call.CallId, target);
        // Destructive: it may be allowed for the turn, never always, and only for this list. The key is the stored name,
        // folded as names are compared (so a list made again under that name in the same turn is covered), never the model's text.
        return new ApprovalNeed(ListTools.ClearReason(list.Name), target)
        {
            TurnKey = ExecuteToolHandler.DestructiveTurnKey(ListTools.Clear) + ":" + ListStore.KeyFor(list.Name),
            TurnLabel = ListTools.ClearTurnLabel(list.Name),
        };
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!ListTools.TryRead(call.ArgumentsJson, needName: true, needItems: false, out var args, out var error))
            return ToolResult.Fail(error, ListTools.Home(ctx));

        var store = ListTools.Store(services);
        var name = args.Name!;
        var change = await store.DeleteAsync(ctx, name, store.CheckedTarget(call.CallId), ct);
        if (change.Kind != ListChangeKind.Done) return ListTools.Failed(change, name, ctx);

        var list = change.List!;
        return ToolResult.Ok($"Deleted “{list.Name}” and its {ListTools.Count(list.Items.Count, "item")}.", ListTools.Of(list));
    }
}
