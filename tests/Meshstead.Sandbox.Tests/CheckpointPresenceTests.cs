namespace Meshstead.Sandbox.Tests;

/// <summary>
/// How a restore reads the helper's <c>test -f</c> on the checkpoint file (<see cref="ContainerWorkspaceStore.PresenceOf"/>). A
/// checkpoint the sandbox calls absent is gone for good to the core (a redo then records its way back as lost), so only
/// <c>test</c>'s own "false" (1) may mean absent. Anything else is a fault (2: test's own error; 125 to 127: the engine
/// could not run the helper) and fails the restore as unavailable. A real helper can't be made to exit with those here:
/// <c>test -f</c> answers 0 or 1 for any path, and the engine's own failures throw before an exit code exists. Hence this
/// check at unit level, of the one place the exit is read.
/// </summary>
public class CheckpointPresenceTests
{
    [Fact]
    public void only_tests_own_false_means_absent()
    {
        ContainerWorkspaceStore.PresenceOf(0).ShouldBeTrue();
        ContainerWorkspaceStore.PresenceOf(1).ShouldBeFalse();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(125)]
    [InlineData(126)]
    [InlineData(127)]
    [InlineData(137)]
    [InlineData(-1)]
    public void any_other_exit_is_a_fault_not_an_absence(int exit) =>
        Should.Throw<InvalidOperationException>(() => ContainerWorkspaceStore.PresenceOf(exit));
}
