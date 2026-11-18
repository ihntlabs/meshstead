using Meshstead.Tools;

namespace Meshstead.Web.Tests;

/// <summary>
/// The test host's <see cref="IWorkspaceRelays"/>: records the org of every cut, in order, and cuts nothing. The real one is the gate's
/// windows (<see cref="EgressWindows.CutOrg"/>); what a cut does to a window and its connections is that class's own tests'. Cleared
/// in <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class RecordingRelays : IWorkspaceRelays
{
    private readonly Lock _lock = new();
    private readonly List<OrgId> _cuts = [];

    public void CutOrg(OrgId org)
    {
        lock (_lock) _cuts.Add(org);
    }

    /// <summary>The org of each cut so far, in order.</summary>
    public IReadOnlyList<OrgId> Cuts
    {
        get { lock (_lock) return [.. _cuts]; }
    }

    public void Clear()
    {
        lock (_lock) _cuts.Clear();
    }
}
