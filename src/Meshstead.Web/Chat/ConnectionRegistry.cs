using Meshstead.Web.Auth;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Chat;

public static class PresenceStatus
{
    public const string Online = "online";
    public const string Away = "away";
    public const string Offline = "offline";
}

public sealed record PersonPresence(Guid PersonId, string Status);
public sealed record PresenceTransition(OrgId Org, PersonId Person, string Previous, string Current);

/// <summary>Which person owns each live hub connection, which threads it has joined, whether its page is visible, and its context (so it can be closed).</summary>
public sealed class ConnectionRegistry
{
    private sealed class Entry(PersonId person, HubCallerContext context)
    {
        public PersonId Person { get; } = person;
        public HubCallerContext Context { get; } = context;
        public HashSet<Guid> Threads { get; } = [];
        public bool Visible { get; set; } = true;
        public OrgId? Org { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _connections = new();

    public void Add(HubCallerContext context, PersonId person)
    {
        lock (_lock) _connections[context.ConnectionId] = new Entry(person, context);
    }

    public PresenceTransition? SetOrg(string connectionId, OrgId org)
    {
        lock (_lock)
        {
            if (!_connections.TryGetValue(connectionId, out var entry)) return null;
            var before = StatusLocked(entry.Person, org);
            entry.Org = org;
            var after = StatusLocked(entry.Person, org);
            return before == after ? null : new PresenceTransition(org, entry.Person, before, after);
        }
    }

    public PresenceTransition? Remove(string connectionId)
    {
        lock (_lock)
        {
            if (!_connections.TryGetValue(connectionId, out var entry)) return null;
            if (entry.Org is not { } org)
            {
                _connections.Remove(connectionId);
                return null;
            }
            var before = StatusLocked(entry.Person, org);
            _connections.Remove(connectionId);
            var after = StatusLocked(entry.Person, org);
            return before == after ? null : new PresenceTransition(org, entry.Person, before, after);
        }
    }

    public bool Join(string connectionId, Guid thread)
    {
        lock (_lock)
        {
            if (!_connections.TryGetValue(connectionId, out var c)) return false;
            c.Threads.Add(thread);
            return true;
        }
    }

    public void Leave(string connectionId, Guid thread)
    {
        lock (_lock)
            if (_connections.TryGetValue(connectionId, out var c)) c.Threads.Remove(thread);
    }

    public PresenceTransition? SetVisibility(string connectionId, bool visible)
    {
        lock (_lock)
        {
            if (!_connections.TryGetValue(connectionId, out var entry)) return null;
            if (entry.Org is not { } org)
            {
                entry.Visible = visible;
                return null;
            }
            var before = StatusLocked(entry.Person, org);
            entry.Visible = visible;
            var after = StatusLocked(entry.Person, org);
            return before == after ? null : new PresenceTransition(org, entry.Person, before, after);
        }
    }

    public IReadOnlyList<PersonPresence> PresenceInOrg(OrgId org)
    {
        lock (_lock)
        {
            return _connections.Values
                .Where(c => c.Org == org)
                .GroupBy(c => c.Person)
                .Select(g => new PersonPresence(g.Key.Value, g.Any(c => c.Visible) ? PresenceStatus.Online : PresenceStatus.Away))
                .ToList();
        }
    }

    private string StatusLocked(PersonId person, OrgId org)
    {
        var any = false;
        foreach (var c in _connections.Values)
        {
            if (c.Person != person || c.Org != org) continue;
            if (c.Visible) return PresenceStatus.Online;
            any = true;
        }
        return any ? PresenceStatus.Away : PresenceStatus.Offline;
    }

    /// <summary>True when any live connection owned by <paramref name="person"/> currently has <paramref name="threadId"/> open and its page visible.</summary>
    public bool IsViewingThread(PersonId person, Guid threadId)
    {
        lock (_lock)
            return _connections.Values.Any(c => c.Person == person && c.Visible && c.Threads.Contains(threadId));
    }

    /// <summary>True when <paramref name="person"/> has at least one live visible connection (PresenceStatus.Online; Away counts as offline for digests).</summary>
    public bool IsOnline(PersonId person)
    {
        lock (_lock)
            return _connections.Values.Any(c => c.Person == person && c.Visible);
    }

    public IReadOnlyList<(string ConnectionId, PersonId Person)> InThread(Guid thread)
    {
        lock (_lock)
            return _connections.Where(kv => kv.Value.Threads.Contains(thread)).Select(kv => (kv.Key, kv.Value.Person)).ToList();
    }

    /// <summary>
    /// Closes every live connection of the person, as a sign-out everywhere does: each client reconnects, and only one whose cookie is
    /// still good gets back in. The person's own new session is among them and reconnects with its new cookie.
    /// </summary>
    public void AbortPerson(Guid person)
    {
        List<HubCallerContext> contexts;
        lock (_lock)
            contexts = _connections.Values.Where(c => c.Person.Value == person).Select(c => c.Context).ToList();
        foreach (var c in contexts) c.Abort();
    }

    /// <summary>Closes live connections belonging to a specific revoked browser session.</summary>
    public void AbortSession(Guid person, Guid sessionId)
    {
        List<HubCallerContext> contexts;
        lock (_lock)
            contexts = _connections.Values
                .Where(c => c.Person.Value == person && c.Context.User?.GetSessionId() == sessionId)
                .Select(c => c.Context)
                .ToList();
        foreach (var c in contexts) c.Abort();
    }

    public IReadOnlyList<string> ConnectionsOf(PersonId person)
    {
        lock (_lock)
            return _connections.Where(kv => kv.Value.Person == person).Select(kv => kv.Key).ToList();
    }
}
