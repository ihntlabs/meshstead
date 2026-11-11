using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests;

public class CheckpointIdTests
{
    [Fact]
    public void turn_and_undo_ids_are_valid()
    {
        var turn = Guid.NewGuid();
        CheckpointId.IsValid(CheckpointId.ForTurn(turn)).ShouldBeTrue();
        CheckpointId.IsValid(CheckpointId.BeforeUndoOf(CheckpointId.ForTurn(turn))).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcde")] // 31 hex
    [InlineData("0123456789abcdef0123456789abcdef/")] // 32 hex + "/"
    [InlineData("undo-undo-0123456789abcdef0123456789abcdef")]
    [InlineData("../0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")] // 32 uppercase hex
    public void anything_else_is_not(string? id)
    {
        CheckpointId.IsValid(id).ShouldBeFalse();
    }
}
