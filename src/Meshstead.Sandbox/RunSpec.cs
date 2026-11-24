namespace Meshstead.Sandbox;

/// <summary>
/// One command for a workspace's container. <paramref name="Timeout"/> is the whole budget of the request: waiting for
/// other commands, the checkpoint and the command itself all count against it. <paramref name="CommandLimit"/>, when
/// given, is the longest the command itself may run, however much of the budget is left. <paramref name="ExtraEnvironment"/>,
/// when given, is fixed text of the service's own making (the Git-transport environment a run's descriptors become,
/// <see cref="Git.GitEnvironment"/>), appended to the machine profile's variables on this one exec only; null leaves the
/// exec's environment exactly the machine's, as every run before protocol 6 had it.
/// </summary>
public sealed record RunSpec(string Workspace, IReadOnlyList<string> Argv, string? Stdin, TimeSpan Timeout, int MaxOutputBytes, string? Checkpoint,
    TimeSpan? CommandLimit = null, IReadOnlyList<string>? ExtraEnvironment = null);
