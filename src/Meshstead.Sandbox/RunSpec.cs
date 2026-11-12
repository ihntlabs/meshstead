namespace Meshstead.Sandbox;

/// <summary>
/// One command for a workspace's container. <paramref name="Timeout"/> is the whole budget of the request: waiting for
/// other commands, the checkpoint and the command itself all count against it. <paramref name="CommandLimit"/>, when
/// given, is the longest the command itself may run, however much of the budget is left.
/// </summary>
public sealed record RunSpec(string Workspace, IReadOnlyList<string> Argv, string? Stdin, TimeSpan Timeout, int MaxOutputBytes, string? Checkpoint,
    TimeSpan? CommandLimit = null);
