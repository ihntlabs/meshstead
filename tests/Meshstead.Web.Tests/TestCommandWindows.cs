using Meshstead.Tools;

namespace Meshstead.Web.Tests;

/// <summary>
/// The test host's <see cref="ICommandWindows"/>: each command's window is kept in <see cref="Opened"/>, and records what
/// <see cref="Records"/> says for its workspace. As the gate's, a window's record is final only once it is closed: until then it reads
/// <see cref="EgressRecord.Empty"/>, so a command that read it while still running would show no connections.
/// </summary>
public sealed class TestCommandWindows : ICommandWindows
{
    private readonly object _gate = new();
    private readonly List<Window> _opened = [];

    /// <summary>What a window of the workspace records, by its key; no connection unless a test says otherwise.</summary>
    public Func<string, EgressRecord> Records { get; set; } = _ => EgressRecord.Empty;

    /// <summary>Every window opened, in order.</summary>
    public IReadOnlyList<Window> Opened
    {
        get { lock (_gate) return [.. _opened]; }
    }

    public Task<ICommandWindow> OpenAsync(string key, OrgId org, RoomId room, CancellationToken ct)
    {
        var window = new Window(key, org, room, Records(key));
        lock (_gate) _opened.Add(window);
        return Task.FromResult<ICommandWindow>(window);
    }

    public void Reset()
    {
        lock (_gate) _opened.Clear();
        Records = _ => EgressRecord.Empty;
    }

    public sealed class Window(string key, OrgId org, RoomId room, EgressRecord record) : ICommandWindow
    {
        private volatile bool _closed;

        public string Key { get; } = key;
        public OrgId Org { get; } = org;
        public RoomId Room { get; } = room;

        /// <summary>Whether the window has been closed.</summary>
        public bool Closed => _closed;

        public EgressRecord Record => _closed ? record : EgressRecord.Empty;

        public void Dispose() => _closed = true;
    }
}
