namespace Meshstead.Tools;

/// <summary>
/// What a command needs of the egress gate: a network window for its workspace, open while it runs (<c>CommandRun.RunAsync</c>).
/// The gate's <see cref="EgressWindows"/> is the one implementation (<see cref="GateCommandWindows"/>); the command tests give their own,
/// so they can say what a window recorded without a connection through the gate.
/// </summary>
public interface ICommandWindows
{
    /// <summary>A window for one command in workspace <paramref name="key"/>, run for <paramref name="org"/> in <paramref name="room"/>.</summary>
    Task<ICommandWindow> OpenAsync(string key, OrgId org, RoomId room, CancellationToken ct);
}

/// <summary>One command's window. Dispose it however the command ends; <see cref="Record"/> is final once it is disposed.</summary>
public interface ICommandWindow : IDisposable
{
    EgressRecord Record { get; }
}

/// <summary>A command's window from the gate's <see cref="EgressWindows"/>, as it is.</summary>
internal sealed class GateCommandWindows(EgressWindows gate) : ICommandWindows
{
    public async Task<ICommandWindow> OpenAsync(string key, OrgId org, RoomId room, CancellationToken ct) =>
        new Opened(await gate.OpenAsync(key, org, room, ct));

    private sealed class Opened(EgressWindow window) : ICommandWindow
    {
        public EgressRecord Record => window.Record;

        public void Dispose() => window.Dispose();
    }
}
