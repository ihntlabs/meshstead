using System.Data.Common;
using System.Text;
using JasperFx;
using Marten;
using Meshstead.Orgs;

namespace Meshstead.Tools;

/// <summary>
/// The one place lists are read and written. A turn sees only the lists that everyone it speaks to may see
/// (<see cref="VisibilityPolicy.UsableFor"/> against the org as it is now), and a list is always found by name
/// among those. People and rooms reach it only as an <see cref="OrgSnapshot"/>: it never loads a room or a person.
/// Registered scoped: one per tool call.
/// <para>
/// A list is shared storage, like a workspace (Task 12d): every change records on the list the tags of what the changing
/// turn had read (<see cref="ToolCallScope.SourceTags"/>), and whether it had no guest listening. Both only ever grow,
/// and are written in the same version-checked write as the change. A read carries the tags
/// (<see cref="VisibilityOf"/>). While a guest is listening, a list written without one is neither read nor changed
/// (<see cref="GuestBlocked"/>): a change's answer can say what is on it.
/// </para>
/// </summary>
public sealed class ListStore(IDocumentSession session, IOrgSnapshotSource snapshots, ToolCallScope call)
{
    public const int MaxNameChars = 100;
    public const int MaxItemChars = 500;
    public const int MaxItemsPerCall = 50;
    public const int MaxItemsPerList = 200;

    /// <summary>How many times a write is tried when another write to the same list got there first.</summary>
    public const int WriteAttempts = 5;

    // What each call's approval check found it would act on, by call id. The check and the run share this
    // instance (one scope per call), so a run can tell when the list changed in between.
    private readonly Dictionary<string, Scope> _checked = new(StringComparer.Ordinal);

    /// <summary>
    /// Where a list made in this turn belongs: the speaker's own scope when the turn speaks to one person, otherwise
    /// the room's.
    /// </summary>
    public static Scope HomeScope(TurnContext ctx) =>
        ctx.Audience.Count == 1 ? Scope.Person(ctx.Speaker) : Scope.Room(ctx.Room);

    /// <summary>
    /// What list names are compared by: trimmed, in Unicode form C, and in lower case (invariant culture). So
    /// "Shopping", " shopping " and "SHOPPING" are one name.
    /// </summary>
    public static string KeyFor(string name) => name.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();

    /// <summary>
    /// The lists in the turn's org whose scope every person in the turn's audience may see, by name. A list whose
    /// scope can't be read is never visible.
    /// </summary>
    public async Task<IReadOnlyList<SharedList>> VisibleAsync(TurnContext ctx, CancellationToken ct) =>
        (await LoadVisibleAsync(ctx, ct)).Lists;

    /// <summary>
    /// Finds a list by name among the visible ones: the one in <see cref="HomeScope"/> first, then the only other one
    /// with that name. When two or more others share the name and none is in the home scope, no list is found and
    /// <see cref="ListLookup.SameName"/> says how many there are.
    /// </summary>
    public async Task<ListLookup> FindAsync(TurnContext ctx, string name, CancellationToken ct) =>
        Find(ctx, (await LoadVisibleAsync(ctx, ct)).Lists, name);

    /// <summary>
    /// How many lists belong to <paramref name="scope"/> (the canonical text of a <see cref="Meshstead.Scope"/>), whoever may
    /// see them: a count for an audit record when a room's lists are deleted with it, never shown with anything of what is on
    /// them.
    /// </summary>
    public static async Task<int> CountInScopeAsync(IQuerySession session, string scope, CancellationToken ct) =>
        await session.Query<SharedList>().CountAsync(l => l.Scope == scope, ct);

    /// <summary>
    /// The lists that belong to <paramref name="room"/> and that <paramref name="viewer"/> may read, against <paramref name="org"/> as
    /// it is now: those whose <see cref="VisibilityOf"/> they pass, and, for a guest, only those no turn without a guest wrote
    /// (<see cref="SharedList.WrittenWithoutGuest"/>). By name. For a download, which reads outside any turn.
    /// </summary>
    public static async Task<IReadOnlyList<SharedList>> InRoomForViewerAsync(IQuerySession query, RoomId room, PersonId viewer, OrgSnapshot org,
        CancellationToken ct)
    {
        var scope = Scope.Room(room).ToString();
        var all = await query.Query<SharedList>().Where(l => l.OrgId == org.Id.Value && l.Scope == scope).ToListAsync(ct);
        var guest = org.People.TryGetValue(viewer, out var role) && role == OrgRole.Guest;
        return [.. all
            .Where(l => Scope.TryParse(l.Scope, out _) && VisibilityPolicy.CanSee(viewer, VisibilityOf(l), org) && !(guest && l.WrittenWithoutGuest))
            .OrderBy(l => l.NameKey, StringComparer.Ordinal)];
    }

    /// <summary>Who may see what is read from <paramref name="list"/>: its scope, and the tags of every turn that changed it.</summary>
    public static Visibility VisibilityOf(SharedList list) =>
        new(ScopeOf(list), list.Tags.ToHashSet(StringComparer.Ordinal), new HashSet<PersonId>(), false);

    /// <summary>A guest is listening to this call, and some turn that changed <paramref name="list"/> had none.</summary>
    public bool GuestBlocked(SharedList list) => call.AudienceHasGuest && list.WrittenWithoutGuest;

    /// <summary>Records on the list what this call's turn had read, and whether it had no guest listening. Only adds.</summary>
    private void Mark(SharedList list)
    {
        list.Tags = [.. list.Tags.Concat(call.SourceTags).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        list.WrittenWithoutGuest |= !call.AudienceHasGuest;
    }

    /// <summary>Records what a call's approval check found the call would act on.</summary>
    public void RememberChecked(string callId, Scope target) => _checked[callId] = target;

    /// <summary>What the approval check of this call found it would act on; null when it found nothing.</summary>
    public Scope? CheckedTarget(string callId) => _checked.TryGetValue(callId, out var s) ? s : null;

    /// <summary>
    /// Adds items to the named list, or makes the list in <see cref="HomeScope"/> when no visible list has that name.
    /// <paramref name="expected"/> is what the call's approval check found it would act on: if the list now found is
    /// in any other scope (or the check found none), nothing is written. Each item is added by the speaker.
    /// </summary>
    public Task<ListChange> AddAsync(TurnContext ctx, string name, IReadOnlyList<string> items, Scope? expected, DateTimeOffset now,
        CancellationToken ct) =>
        WriteAsync(async () =>
        {
            var (org, visible) = await LoadVisibleAsync(ctx, ct);
            var lookup = Find(ctx, visible, name);
            if (lookup.Unclear) return ListChange.Of(ListChangeKind.Unclear, null, lookup.SameName);

            var list = lookup.List;
            var created = list is null;
            if (list is null)
            {
                var home = HomeScope(ctx);
                if (expected != home) return ListChange.Of(ListChangeKind.Changed, null);
                // Fail closed: never make a list that the people this turn speaks to could not all read.
                if (!VisibilityPolicy.UsableFor(ctx.Audience, Visibility.Of(home), org)) return ListChange.Of(ListChangeKind.NotHere, null);
                list = new SharedList
                {
                    Id = Guid.NewGuid(),
                    OrgId = ctx.Org.Value,
                    Name = name.Trim(),
                    NameKey = KeyFor(name),
                    Scope = home.ToString(),
                };
            }
            else if (expected != ScopeOf(list))
            {
                return ListChange.Of(ListChangeKind.Changed, list);
            }
            else if (GuestBlocked(list))
            {
                return ListChange.Of(ListChangeKind.GuestBlocked, list);
            }

            if (list.Items.Count + items.Count > MaxItemsPerList) return ListChange.Of(ListChangeKind.Full, list);

            list.Items.AddRange(items.Select(t => new ListItem { Text = t, AddedAt = now, AddedBy = ctx.Speaker.Value }));
            list.UpdatedAt = now;
            Mark(list);
            if (created) session.Insert(list);
            else session.Update(list);
            return ListChange.Of(ListChangeKind.Done, list, created: created);
        }, ct);

    /// <summary>
    /// Marks done the items on the named list whose text matches one given (trimmed, ignoring case). Nothing is written
    /// unless the list found is the one the approval check found.
    /// </summary>
    public Task<ListChange> MarkDoneAsync(TurnContext ctx, string name, IReadOnlyList<string> items, Scope? expected, DateTimeOffset now,
        CancellationToken ct) =>
        WriteAsync(async () =>
        {
            var lookup = await FindAsync(ctx, name, ct);
            if (lookup.Unclear) return ListChange.Of(ListChangeKind.Unclear, null, lookup.SameName);
            if (lookup.List is not { } list) return ListChange.Of(ListChangeKind.NotFound, null);
            if (expected != ScopeOf(list)) return ListChange.Of(ListChangeKind.Changed, list);
            // Checked on the list as just loaded: its answer would say which items are on it.
            if (GuestBlocked(list)) return ListChange.Of(ListChangeKind.GuestBlocked, list);

            var wanted = items.Select(t => t.Trim()).ToList();
            var marked = new List<string>();
            var missing = new List<string>();
            foreach (var text in wanted)
            {
                var matches = list.Items.Where(i => string.Equals(i.Text.Trim(), text, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 0)
                {
                    missing.Add(text);
                    continue;
                }
                foreach (var item in matches.Where(i => !i.Done))
                {
                    item.Done = true;
                    marked.Add(item.Text);
                }
            }

            if (marked.Count > 0)
            {
                list.UpdatedAt = now;
                Mark(list);
                session.Update(list);
            }
            return ListChange.Of(ListChangeKind.Done, list, marked: marked, missing: missing);
        }, ct);

    /// <summary>Deletes the named list. Nothing is deleted unless the list found is the one the approval check found.</summary>
    public Task<ListChange> DeleteAsync(TurnContext ctx, string name, Scope? expected, CancellationToken ct) =>
        WriteAsync(async () =>
        {
            var lookup = await FindAsync(ctx, name, ct);
            if (lookup.Unclear) return ListChange.Of(ListChangeKind.Unclear, null, lookup.SameName);
            if (lookup.List is not { } list) return ListChange.Of(ListChangeKind.NotFound, null);
            if (expected != ScopeOf(list)) return ListChange.Of(ListChangeKind.Changed, list);
            if (GuestBlocked(list)) return ListChange.Of(ListChangeKind.GuestBlocked, list);

            session.Delete(list);
            return ListChange.Of(ListChangeKind.Done, list);
        }, ct);

    /// <summary>The scope of a list that <see cref="VisibleAsync"/> returned (those all have a readable scope).</summary>
    public static Scope ScopeOf(SharedList list) =>
        Scope.TryParse(list.Scope, out var s) ? s : throw new InvalidOperationException($"List {list.Id} has an unreadable scope.");

    /// <summary>
    /// Runs one read-and-write, and saves what it staged. When another write to the same list got there first (its
    /// version moved on, or the same new list was made at the same moment) it reads again and tries again, up to
    /// <see cref="WriteAttempts"/> times; then it gives up with <see cref="ListChangeKind.Busy"/>.
    /// </summary>
    private async Task<ListChange> WriteAsync(Func<Task<ListChange>> attempt, CancellationToken ct)
    {
        for (var n = 1; ; n++)
        {
            session.EjectAllPendingChanges();
            var change = await attempt();
            if (change.Kind != ListChangeKind.Done) return change;
            try
            {
                await session.SaveChangesAsync(ct);
                return change;
            }
            catch (Exception e) when (IsLostRace(e))
            {
                if (n == WriteAttempts) return ListChange.Of(ListChangeKind.Busy, change.List);
            }
        }
    }

    /// <summary>
    /// A write that lost to another: the list's version moved on (optimistic concurrency), or the unique index on
    /// (org, scope, name) refused a second list of the same name.
    /// </summary>
    private static bool IsLostRace(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            if (x is ConcurrencyException) return true;
            if (x is DbException { SqlState: "23505" }) return true;
            if (x is AggregateException agg && agg.InnerExceptions.Any(IsLostRace)) return true;
        }
        return false;
    }

    private async Task<(OrgSnapshot Org, IReadOnlyList<SharedList> Lists)> LoadVisibleAsync(TurnContext ctx, CancellationToken ct)
    {
        var org = await snapshots.GetAsync(ctx.Org, ct);
        var all = await session.Query<SharedList>().Where(l => l.OrgId == ctx.Org.Value).ToListAsync(ct);
        var visible = all
            .Where(l => Scope.TryParse(l.Scope, out var s) && VisibilityPolicy.UsableFor(ctx.Audience, Visibility.Of(s), org))
            .OrderBy(l => l.NameKey, StringComparer.Ordinal)
            .ThenBy(l => l.Scope, StringComparer.Ordinal)
            .ToList();
        return (org, visible);
    }

    private static ListLookup Find(TurnContext ctx, IReadOnlyList<SharedList> visible, string name)
    {
        var key = KeyFor(name);
        var home = HomeScope(ctx);
        var same = visible.Where(l => l.NameKey == key).ToList();
        if (same.FirstOrDefault(l => ScopeOf(l) == home) is { } mine) return new ListLookup(mine, same.Count);
        return same.Count == 1 ? new ListLookup(same[0], 1) : new ListLookup(null, same.Count);
    }
}

/// <summary>
/// A list found by name. <see cref="SameName"/> is how many visible lists have that name; when no list was found
/// and it is two or more, the name is <see cref="Unclear"/>.
/// </summary>
public sealed record ListLookup(SharedList? List, int SameName)
{
    public bool Unclear => List is null && SameName > 1;
}

public enum ListChangeKind
{
    /// <summary>The change was made (or, for marking done, there was nothing left to mark).</summary>
    Done,
    /// <summary>No visible list has that name.</summary>
    NotFound,
    /// <summary>Two or more visible lists have that name, and none is in the home scope.</summary>
    Unclear,
    /// <summary>The list found now is not the one the approval check found.</summary>
    Changed,
    /// <summary>The list would hold more than <see cref="ListStore.MaxItemsPerList"/> items.</summary>
    Full,
    /// <summary>The home scope is not one that everyone this turn speaks to may see, so no list is made there.</summary>
    NotHere,
    /// <summary>Other writes kept getting there first.</summary>
    Busy,
    /// <summary>A guest is listening, and the list was written by a turn that had none: nothing is changed.</summary>
    GuestBlocked,
}

/// <summary>What a write did. <see cref="List"/> is the list as written (or as found, when nothing was written).</summary>
public sealed record ListChange(ListChangeKind Kind, SharedList? List, int SameName, bool Created,
    IReadOnlyList<string> Marked, IReadOnlyList<string> Missing)
{
    public static ListChange Of(ListChangeKind kind, SharedList? list, int sameName = 0, bool created = false,
        IReadOnlyList<string>? marked = null, IReadOnlyList<string>? missing = null) =>
        new(kind, list, sameName, created, marked ?? [], missing ?? []);
}
