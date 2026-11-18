using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>
/// The core's network windows, one singleton: a workspace's connections are accepted only while a command of that workspace runs.
/// <list type="bullet">
/// <item><see cref="OpenAsync"/> opens a command's window and reads the policy once. The window is registered before that read, refusing
/// until the policy arrives, so a <see cref="CutOrg"/> during the read applies: the window stays <see cref="EgressPolicy.Off"/> though
/// the read then answers on. Disposing the window closes it, and the last window of a workspace to close cuts that workspace's
/// connections (<see cref="EgressEnd.CommandEnded"/>).</item>
/// <item><see cref="Register"/> attaches a new connection to every window of its workspace open now, before it is decided.</item>
/// <item><see cref="CutOrg"/> turns every window of the org off and cuts every live connection whose key has a window of the org, dialling
/// ones included (<see cref="EgressEnd.SwitchedOff"/>): not only the connections registered with those windows, since a connection whose
/// window closed stays live while another window of its key is open. A key with no open window has no live connection to cut, because
/// its last close cut them.</item>
/// </list>
/// The bodies are inert for now: a connection is attached to no window, so it reads as no command running and nothing is allowed.
/// </summary>
public sealed class EgressWindows(IEgressPolicySource policies)
{
    /// <summary>
    /// A window for one command in workspace <paramref name="key"/>, run for <paramref name="org"/> in <paramref name="room"/>. It is
    /// registered before the policy is read, so a <see cref="CutOrg"/> for <paramref name="org"/> during the read applies and the window
    /// stays <see cref="EgressPolicy.Off"/>.
    /// </summary>
    public async Task<EgressWindow> OpenAsync(string key, OrgId org, RoomId room, CancellationToken ct) =>
        new(key, await policies.ReadAsync(org, room, ct));

    /// <summary>A connection arriving on workspace <paramref name="key"/>'s socket, attached to the windows of that key open now.</summary>
    public EgressConnection Register(string key) => new(key);

    /// <summary>
    /// Turns every window of <paramref name="org"/> off, those still reading their policy included, and cuts every live connection whose
    /// key has a window of <paramref name="org"/>, whichever windows it was registered with. Idempotent.
    /// </summary>
    public void CutOrg(OrgId org) { }
}

/// <summary>
/// One command's network window. <see cref="Policy"/> is what it read when it opened, until a cut turns it to
/// <see cref="EgressPolicy.Off"/>; <see cref="Record"/> is what its connections did. Dispose it however the command ends.
/// </summary>
public sealed class EgressWindow : IDisposable
{
    internal EgressWindow(string key, EgressPolicy policy) => (Key, Policy) = (key, policy);

    public string Key { get; }

    public EgressPolicy Policy { get; }

    /// <summary>What the window's connections did so far; final once it is disposed.</summary>
    public EgressRecord Record => EgressRecord.Empty;

    /// <summary>Closes the window. Idempotent.</summary>
    public void Dispose() { }
}

/// <summary>
/// One connection from a workspace, from before its decision until it ends. <see cref="Policy"/> is the policy of the windows it counts
/// for that are still open, each field true only when it is true in every one of them, and null when none is open: the gate decides
/// on it, and checks it again after the dial. <see cref="Cut"/> fires when the connection is cut, and <see cref="End"/> then says why.
/// It stays live after the windows it was registered with close while another window of its key is open, and a
/// <see cref="EgressWindows.CutOrg"/> for that window's org cuts it then too.
/// </summary>
public sealed class EgressConnection
{
    internal EgressConnection(string key) => Key = key;

    public string Key { get; }

    public EgressPolicy? Policy => null;

    public CancellationToken Cut => CancellationToken.None;

    public EgressEnd? End => null;
}

/// <summary>
/// What one command's connections did: how many were allowed and refused, the bytes each way, and one row per host, port and verdict,
/// at most <see cref="MaxRows"/> of them; <see cref="More"/> counts the rows left out after those.
/// </summary>
public sealed record EgressRecord(int Allowed, int Refused, long Up, long Down, IReadOnlyList<EgressRow> Rows, int More)
{
    public const int MaxRows = 32;

    /// <summary>No connection.</summary>
    public static EgressRecord Empty { get; } = new(0, 0, 0, 0, [], 0);
}

/// <summary>
/// The connections of a command to one host and port with one verdict (<see cref="EgressAnswer.Ok"/> when allowed): how many, the bytes
/// each way, and <see cref="Cut"/> when one of them was cut (<see cref="EgressEnd.CommandEnded"/> while bytes still flowed, or
/// <see cref="EgressEnd.SwitchedOff"/>). <see cref="Host"/> is null exactly when the verdict is <see cref="EgressRefusal.CarriesKey"/>:
/// that host is never kept.
/// </summary>
public sealed record EgressRow(string? Host, int Port, EgressAnswer Verdict, int Count, long Up, long Down, EgressEnd? Cut);
