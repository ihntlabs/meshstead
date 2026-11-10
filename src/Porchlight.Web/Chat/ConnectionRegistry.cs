namespace Porchlight.Web.Chat;

/// <summary>Which person owns each live hub connection, and which threads it has joined.</summary>
public sealed class ConnectionRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (PersonId Person, HashSet<Guid> Threads)> _connections = new();

    public void Add(string connectionId, PersonId person)
    {
        lock (_lock) _connections[connectionId] = (person, []);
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

    public IReadOnlyList<(string ConnectionId, PersonId Person)> InThread(Guid thread)
    {
        lock (_lock)
            return _connections.Where(kv => kv.Value.Threads.Contains(thread)).Select(kv => (kv.Key, kv.Value.Person)).ToList();
    }

    public IReadOnlyList<string> ConnectionsOf(PersonId person)
    {
        lock (_lock)
            return _connections.Where(kv => kv.Value.Person == person).Select(kv => kv.Key).ToList();
    }
}
