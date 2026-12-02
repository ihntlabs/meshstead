using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Chat;

/// <summary>Which person owns each live hub connection, which threads it has joined, whether its page is visible, and its context (so it can be closed).</summary>
public sealed class ConnectionRegistry
{
    private sealed class Entry(PersonId person, HubCallerContext context)
    {
        public PersonId Person { get; } = person;
        public HubCallerContext Context { get; } = context;
        public HashSet<Guid> Threads { get; } = [];
        public bool Visible { get; set; } = true;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _connections = new();

    public void Add(HubCallerContext context, PersonId person)
    {
        lock (_lock) _connections[context.ConnectionId] = new Entry(person, context);
    }

    public void Remove(string connectionId)
    {
        lock (_lock) _connections.Remove(connectionId);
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

    public void SetVisibility(string connectionId, bool visible)
    {
        lock (_lock)
            if (_connections.TryGetValue(connectionId, out var c)) c.Visible = visible;
    }

    /// <summary>True when any live connection owned by <paramref name="person"/> currently has <paramref name="threadId"/> open and its page visible.</summary>
    public bool IsViewingThread(PersonId person, Guid threadId)
    {
        lock (_lock)
            return _connections.Values.Any(c => c.Person == person && c.Visible && c.Threads.Contains(threadId));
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

    public IReadOnlyList<string> ConnectionsOf(PersonId person)
    {
        lock (_lock)
            return _connections.Where(kv => kv.Value.Person == person).Select(kv => kv.Key).ToList();
    }
}
