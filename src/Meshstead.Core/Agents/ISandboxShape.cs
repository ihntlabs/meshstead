namespace Meshstead.Agents;

/// <summary>
/// What the sandbox is, as far as an agent's prompt and the admin page need to know: true when it runs each machine as a microVM
/// whose guest runs compose stacks on its own network, so every workspace with sudo runs containers whatever the agent's flag.
/// The implementation (Meshstead.Tools' <c>SandboxShape</c>) asks the sandbox's status now and then and remembers the answer.
/// </summary>
public interface ISandboxShape
{
    ValueTask<bool> MicroVmContainersAsync(CancellationToken ct);
}
