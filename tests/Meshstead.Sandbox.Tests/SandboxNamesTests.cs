using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests;

public class SandboxNamesTests
{
    [Fact]
    public void no_workspace_volume_is_ever_a_checkpoint_volume()
    {
        var g = Guid.NewGuid();
        var keys = new List<string> { WorkspaceKey.ForRoom(g) };
        foreach (var agent in new[] { "jules", "ckpt", "jules-ckpt", "ckpt-jules", "r-ckpt" })
        {
            keys.Add(WorkspaceKey.ForRoom(g, agent));
            keys.Add(WorkspaceKey.ForPerson(g, agent));
        }

        var workspaces = keys.Select(k => SandboxNames.WorkspaceVolume("meshstead-ws", k)).ToHashSet();
        var checkpoints = keys.Select(k => SandboxNames.CheckpointVolume("meshstead-ws", k)).ToHashSet();
        workspaces.Intersect(checkpoints).ShouldBeEmpty();
    }
}
