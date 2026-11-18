namespace Meshstead.Tools;

/// <summary>
/// What cuts an org's open relays: <see cref="CutOrg"/> turns every window of the org off and closes its live connections
/// (<see cref="EgressWindows.CutOrg"/>). A seam of its own so the switch's handler can be proved with a recording stand-in while the
/// gate's bodies are built; the host's is <see cref="EgressWindowsRelays"/>.
/// </summary>
public interface IWorkspaceRelays
{
    void CutOrg(OrgId org);
}

/// <summary>The host's <see cref="IWorkspaceRelays"/>: the gate's windows.</summary>
public sealed class EgressWindowsRelays(EgressWindows windows) : IWorkspaceRelays
{
    public void CutOrg(OrgId org) => windows.CutOrg(org);
}
