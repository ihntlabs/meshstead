using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// <c>PIP_REQUIRE_VIRTUALENV=1</c> is in the environment of every profile whose system folders the agent cannot write (scratch, whose root
/// is read-only, and rooms, whose system paths are root's) and nowhere else. There, with
/// <c>PYTHONNOUSERSITE=1</c> also set, <c>pip install --user</c> prints "Successfully installed" and exits 0 for a package Python
/// can never import; with the variable pip stops both that and a plain install with "Could not find an activated virtualenv". A
/// person's own workspace (writable root, sudo, pip's two folders given to it at start, the image's <c>pip.conf</c>) installs with plain pip as documented and must not have it.
/// The profile is chosen from the key, as the sandbox chooses it.
/// </summary>
public class PipRequiresVenvTests
{
    private const string Variable = "PIP_REQUIRE_VIRTUALENV=1";

    private static IList<string> EnvironmentOf(string key) => SealFlags.Environment(SealFlags.ProfileOf(key), "PATH=/usr/bin");

    [Fact]
    public void a_shared_rooms_workspace_requires_a_venv_for_pip()
    {
        EnvironmentOf(WorkspaceKey.ForRoom(Guid.NewGuid())).ShouldContain(Variable);
    }

    [Fact]
    public void a_scratch_workspace_does_too_its_root_is_read_only()
    {
        EnvironmentOf(WorkspaceKey.ForScratch(Guid.NewGuid())).ShouldContain(Variable);
    }

    [Fact]
    public void a_persons_own_workspace_does_not()
    {
        var env = EnvironmentOf(WorkspaceKey.ForPerson(Guid.NewGuid(), "jules"));

        env.ShouldNotContain(e => e.StartsWith("PIP_", StringComparison.Ordinal));
        // Control: it is the same environment otherwise, the user site closed as in every profile.
        env.ShouldContain("PYTHONNOUSERSITE=1");
    }
}
