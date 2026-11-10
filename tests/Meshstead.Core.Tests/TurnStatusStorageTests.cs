using Meshstead.Rooms;

namespace Meshstead.Core.Tests;

/// <summary>
/// Marten stores enums as numbers, so a turn saved by an older build must read back as the same status.
/// New statuses go at the end; these numbers never change.
/// </summary>
public class TurnStatusStorageTests
{
    [Theory]
    [InlineData(TurnStatus.Queued, 0)]
    [InlineData(TurnStatus.Started, 1)]
    [InlineData(TurnStatus.Completed, 2)]
    [InlineData(TurnStatus.Failed, 3)]
    [InlineData(TurnStatus.Passed, 4)]
    [InlineData(TurnStatus.Skipped, 5)]
    [InlineData(TurnStatus.AwaitingApproval, 6)]
    public void stored_status_numbers_never_change(TurnStatus status, int stored) => ((int)status).ShouldBe(stored);
}
