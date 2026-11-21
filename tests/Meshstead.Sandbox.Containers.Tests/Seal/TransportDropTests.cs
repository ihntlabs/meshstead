using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// A request that arrives as the socket-activated engine exits after its idle timeout is dropped with no response, and Docker.DotNet
/// answers it with an <see cref="HttpRequestException"/> (it opens a fresh socket per request, so this is not a reused connection). Such
/// an error says nothing about the container, so each production call the runner relies on asks the engine once more; an answer from
/// the engine (a refusal, an error, a not-found) is never retried. These rows pin that through the real runner against real Podman.
/// </summary>
[Collection("podman")]
public sealed class TransportDropTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();

    /// <summary>The machine these rows reuse is a room's that is not kept, the one setting under which removal paths serve it.</summary>
    private static void NotKept(SandboxSettings s) => s.KeepStopped = false;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    /// <summary>Far past every bound the runner may take: a hang fails the test instead of stalling the suite.</summary>
    private static readonly TimeSpan Hung = TimeSpan.FromSeconds(60);

    // ---- the runner's own inspect (PodmanBackend.InspectAsync) ---------------------------------------------------------------

    [Fact]
    public async Task an_inspect_dropped_as_the_engine_exits_is_asked_once_more()
    {
        var (runner, docker, id) = await Runner();
        var name = SandboxNames.Container(_prefix, _key);
        var looked = docker.InspectAttempts(name);   // the machine's own make already looked once
        docker.DropInspectTransport(name);

        (await runner.Machines.EnsureAsync(_key, CancellationToken.None)).ShouldBe(id);
        docker.InspectAttempts(name).ShouldBe(looked + 2);
    }

    [Fact]
    public async Task an_inspect_dropped_on_both_tries_fails_plainly()
    {
        var (runner, docker, id) = await Runner();
        var name = SandboxNames.Container(_prefix, _key);
        var looked = docker.InspectAttempts(name);
        docker.DropInspectTransport(name, times: 2);

        await Should.ThrowAsync<HttpRequestException>(() => runner.Machines.EnsureAsync(_key, CancellationToken.None).WaitAsync(Hung));
        docker.InspectAttempts(name).ShouldBe(looked + 2);
    }

    [Fact]
    public async Task an_inspect_the_engine_answers_is_never_retried()
    {
        var (runner, docker, id) = await Runner();
        var name = SandboxNames.Container(_prefix, _key);
        var looked = docker.InspectAttempts(name);
        docker.FaultInspect(name);

        await Should.ThrowAsync<DockerApiException>(() => runner.Machines.EnsureAsync(_key, CancellationToken.None).WaitAsync(Hung));
        docker.InspectAttempts(name).ShouldBe(looked + 1);
    }

    // ---- the removal (PodmanBackend.RemoveContainerAsync) --------------------------------------------------------------------

    [Fact]
    public async Task a_remove_dropped_as_the_engine_exits_is_asked_once_more()
    {
        var (runner, docker, id) = await Runner();
        docker.DropRemoveTransport(id);
        var ran = false;

        await runner.Machines.PreemptAsync(_key, () => { ran = true; return Task.FromResult(0); }, CancellationToken.None).WaitAsync(Hung);
        ran.ShouldBeTrue();
        docker.RemoveAttempts(id).ShouldBe(2);
        await GoneAsync(id);
    }

    [Fact]
    public async Task a_remove_answer_dropped_after_the_engine_carried_it_out_counts_as_done()
    {
        // The engine did the removal but the answer was lost with its exiting socket: the retry sees no such container, which is
        // the same done the removal promised.
        var (runner, docker, id) = await Runner();
        docker.DropRemoveAnswer(id);
        var ran = false;

        await runner.Machines.PreemptAsync(_key, () => { ran = true; return Task.FromResult(0); }, CancellationToken.None).WaitAsync(Hung);
        ran.ShouldBeTrue();
        docker.RemoveAttempts(id).ShouldBe(2);
        await GoneAsync(id);
    }

    [Fact]
    public async Task a_remove_dropped_on_both_tries_keeps_the_machine_and_fails_the_preempt()
    {
        var (runner, docker, id) = await Runner();
        docker.DropRemoveTransport(id, times: 2);
        var ran = false;

        await Should.ThrowAsync<HttpRequestException>(() =>
            runner.Machines.PreemptAsync(_key, () => { ran = true; return Task.FromResult(0); }, CancellationToken.None).WaitAsync(Hung));
        ran.ShouldBeFalse();
        docker.RemoveAttempts(id).ShouldBe(2);
        (await Exists(id)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_remove_the_engine_refuses_is_not_retried()
    {
        var (runner, docker, id) = await Runner();
        docker.FaultRemove(id);

        await Should.ThrowAsync<DockerApiException>(() =>
            runner.Machines.PreemptAsync(_key, () => Task.FromResult(0), CancellationToken.None).WaitAsync(Hung));
        docker.RemoveAttempts(id).ShouldBe(1);
    }

    // ---- the exec's exit code (PodmanExecSession.ExitCodeAsync) ----------------------------------------------------------------
    //
    // The poll count is not pinned on the success row: between the stream's end and the engine recording the exit code the exec may
    // still read as running, so a poll or two can pass through before the decisive one. The drops are pinned instead: exactly one on
    // the retry row, exactly two (both tries) on the persistent one.

    [Fact]
    public async Task an_exec_exit_inspect_dropped_as_the_engine_exits_is_asked_once_more()
    {
        var (runner, docker, id) = await Runner();
        docker.DropExecInspectTransport();

        var result = await PodmanFixture.Bash(runner, _key, "echo ok").WaitAsync(Hung);
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("ok\n");
        docker.ExecInspectDrops.ShouldBe(1);
    }

    [Fact]
    public async Task an_exec_exit_inspect_dropped_on_both_tries_leaves_the_run_lost()
    {
        var (runner, docker, id) = await Runner();
        docker.DropExecInspects();

        var result = await PodmanFixture.Bash(runner, _key, "echo ok").WaitAsync(Hung);
        result.End.ShouldBe(RunEnd.Lost);
        result.Stdout.ShouldBe("ok\n");
        docker.ExecInspectDrops.ShouldBe(2);
    }

    [Fact]
    public async Task an_exec_exit_inspect_the_engine_refuses_is_not_retried()
    {
        var (runner, docker, id) = await Runner();
        docker.FaultExecInspect();

        var result = await PodmanFixture.Bash(runner, _key, "echo ok").WaitAsync(Hung);
        result.End.ShouldBe(RunEnd.Lost);
        docker.ExecInspectAttempts.ShouldBe(1);
    }

    // ---- the rig ---------------------------------------------------------------------------------------------------------------

    /// <summary>A runner whose machine exists and whose engine drops nothing until a test arms it.</summary>
    private async Task<(ContainerSandboxRunner Runner, StalledEngineTests.StallingDocker Docker, string Id)> Runner()
    {
        var docker = new StalledEngineTests.StallingDocker(podman.Docker);
        var runner = await podman.StartRunnerAsync(_prefix, docker: docker, configure: NotKept);
        return (runner, docker, await runner.Machines.EnsureAsync(_key, CancellationToken.None));
    }

    private async Task<bool> Exists(string id)
    {
        try
        {
            await podman.Docker.Containers.InspectContainerAsync(id);
            return true;
        }
        catch (DockerContainerNotFoundException)
        {
            return false;
        }
    }

    /// <summary>The container is gone: the engine answers not found.</summary>
    private async Task GoneAsync(string id) =>
        await Should.ThrowAsync<DockerContainerNotFoundException>(() => podman.Docker.Containers.InspectContainerAsync(id));
}
