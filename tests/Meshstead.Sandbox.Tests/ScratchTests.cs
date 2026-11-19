// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Net;
using System.Net.Http.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Tests.Api;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// A scratch workspace (<see cref="WorkspaceKey.ForScratch"/>) on real rootless Podman, through the service's own routes:
/// sealed like any workspace (no network), and gone, container and volume, as soon as the run in it has ended.
/// </summary>
[Collection("podman")]
public sealed class ScratchTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    /// <summary>
    /// Reads the file it was given, then lists the network interfaces the container can see: only the loopback when it has no
    /// network. (A dial to a public address is no test of that: it fails from a host with no route whatever the container
    /// has, and so cannot tell a sealed container from an open one.)
    /// </summary>
    private const string ReadThenListInterfaces = "cat input/1.txt; echo; ls /sys/class/net | paste -sd,";

    [Fact]
    public async Task a_scratch_workspace_has_no_network_and_is_gone_after_the_run()
    {
        var scratch = WorkspaceKey.ForScratch(Guid.NewGuid());
        var kept = WorkspaceKey.ForRoom(Guid.NewGuid());
        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);

        // The inputs go in first, as a check's would; this makes the workspace.
        (await Write(client, scratch, "page text")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, scratch))).ShouldBeTrue("the inputs were not written");

        var result = await Run(client, scratch, ReadThenListInterfaces);

        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("page text\nlo\n");
        result.Checkpoint.ShouldBe(CheckpointState.None);
        (await ContainersOf(scratch)).ShouldBeEmpty("the scratch workspace's container outlived its run");
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, scratch))).ShouldBeFalse("the scratch workspace's files outlived its run");
        (await VolumeExists(SandboxNames.CheckpointVolume(_prefix, scratch))).ShouldBeFalse();

        // Control: the same steps in an ordinary workspace leave its container and its files where they were.
        (await Write(client, kept, "page text")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Run(client, kept, ReadThenListInterfaces)).Stdout.ShouldBe("page text\nlo\n");
        (await ContainersOf(kept)).ShouldHaveSingleItem();
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, kept))).ShouldBeTrue();
    }

    // ---- what the sandbox itself sweeps up: nothing depends on a caller finishing what it started ----

    private TimeSpan PastIdle => TimeSpan.FromSeconds(podman.Settings(_prefix).IdleSeconds + 1);

    private Task<RunResult> WriteInput(PodmanSandboxRunner runner, string key) =>
        PodmanFixture.Bash(runner, key, "mkdir -p input && printf 'page text' > input/1.txt");

    [Fact]
    public async Task a_scratch_workspace_written_and_never_run_is_gone_when_the_idle_reaper_has_passed()
    {
        var clock = new ManualTimeProvider();
        var runner = await podman.StartRunnerAsync(_prefix, time: clock);
        var scratch = WorkspaceKey.ForScratch(Guid.NewGuid());
        var kept = WorkspaceKey.ForRoom(Guid.NewGuid());
        (await WriteInput(runner, scratch)).ExitCode.ShouldBe(0);
        (await WriteInput(runner, kept)).ExitCode.ShouldBe(0);
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, scratch))).ShouldBeTrue("the inputs were not written");

        clock.Advance(PastIdle);
        (await runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(2);

        (await ContainersOf(scratch)).ShouldBeEmpty();
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, scratch))).ShouldBeFalse("the scratch workspace's files outlived the reaper");
        (await VolumeExists(SandboxNames.CheckpointVolume(_prefix, scratch))).ShouldBeFalse();
        // Control: an ordinary workspace keeps its files; a room's machine is kept too (Task 6), asleep.
        (await podman.Docker.Containers.InspectContainerAsync((await ContainersOf(kept)).ShouldHaveSingleItem())).State.Running.ShouldBeFalse();
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, kept))).ShouldBeTrue();
    }

    [Fact]
    public async Task a_scratch_volume_with_no_container_is_removed_by_the_idle_reaper()
    {
        var clock = new ManualTimeProvider();
        var runner = await podman.StartRunnerAsync(_prefix, time: clock);
        var scratch = WorkspaceKey.ForScratch(Guid.NewGuid());
        var kept = WorkspaceKey.ForRoom(Guid.NewGuid());
        foreach (var key in new[] { scratch, kept })
        {
            (await WriteInput(runner, key)).ExitCode.ShouldBe(0);
            await podman.Docker.Containers.RemoveContainerAsync((await ContainersOf(key)).Single(), new ContainerRemoveParameters { Force = true });
            (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, key))).ShouldBeTrue();
        }

        (await runner.Containers.ReapIdleAsync(CancellationToken.None)).ShouldBe(0);

        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, scratch))).ShouldBeFalse("a scratch volume with no container stayed for ever");
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, kept))).ShouldBeTrue("control: an ordinary workspace's files are never swept");
    }

    [Fact]
    public async Task starting_the_service_removes_the_scratch_workspaces_an_earlier_start_left()
    {
        var earlier = await podman.StartRunnerAsync(_prefix);
        var withContainer = WorkspaceKey.ForScratch(Guid.NewGuid());
        var volumeOnly = WorkspaceKey.ForScratch(Guid.NewGuid());
        var kept = WorkspaceKey.ForRoom(Guid.NewGuid());
        foreach (var key in new[] { withContainer, volumeOnly, kept }) (await WriteInput(earlier, key)).ExitCode.ShouldBe(0);
        await podman.Docker.Containers.RemoveContainerAsync((await ContainersOf(volumeOnly)).Single(), new ContainerRemoveParameters { Force = true });

        var restarted = await podman.StartRunnerAsync(_prefix);
        await restarted.Containers.ReapOrphansAsync(CancellationToken.None);

        foreach (var key in new[] { withContainer, volumeOnly })
        {
            (await ContainersOf(key)).ShouldBeEmpty();
            (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, key))).ShouldBeFalse($"{key} survived a restart");
        }
        // Control: an ordinary workspace's files survive it.
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, kept))).ShouldBeTrue();
    }

    [Fact]
    public async Task a_deleted_scratch_workspace_leaves_no_entry_behind_but_an_ordinary_one_keeps_its_lock()
    {
        var runner = await podman.StartRunnerAsync(_prefix);
        var before = runner.Containers.TrackedWorkspaces;
        var scratch = WorkspaceKey.ForScratch(Guid.NewGuid());
        var room = WorkspaceKey.ForRoom(Guid.NewGuid());
        (await WriteInput(runner, scratch)).ExitCode.ShouldBe(0);
        (await WriteInput(runner, room)).ExitCode.ShouldBe(0);
        runner.Containers.TrackedWorkspaces.ShouldBe(before + 2);

        await runner.DeleteWorkspaceAsync(scratch, CancellationToken.None);
        await runner.DeleteWorkspaceAsync(room, CancellationToken.None);

        runner.Containers.TrackedWorkspaces.ShouldBe(before + 1);
    }

    private static Task<HttpResponseMessage> Write(HttpClient client, string key, string text) =>
        client.PutAsJsonAsync($"/v1/workspaces/{key}/files?path=input/1.txt", new WriteFileRequest(text));

    private static async Task<RunResult> Run(HttpClient client, string key, string command)
    {
        var response = await client.PostAsJsonAsync($"/v1/workspaces/{key}/runs", new RunRequest(command, null, 30));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<RunResult>())!;
    }

    private async Task<bool> VolumeExists(string name)
    {
        try
        {
            await podman.Docker.Volumes.InspectAsync(name);
            return true;
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>The workspace containers (not helpers) the engine holds for the key.</summary>
    private async Task<IList<string>> ContainersOf(string key)
    {
        var name = SandboxNames.Container(_prefix, key);
        var all = await podman.Docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/') == name)).Select(c => c.ID).ToList();
    }
}

/// <summary>What a scratch key is, and what the service does with one, against a recording runner (no engine).</summary>
public class ScratchApiTests
{
    private const string Token = "test-token-0123456789abcdef0123456789abcdef";
    private static readonly Guid Run = Guid.Parse("0123456789abcdef0123456789abcdef");
    private static readonly string Ckpt = CheckpointId.ForTurn(Guid.Parse("fedcba9876543210fedcba9876543210"));

    // ---- the key ---------------------------------------------------------------------------------------------

    [Fact]
    public void scratch_keys_are_valid_and_nothing_else_is()
    {
        var key = WorkspaceKey.ForScratch(Run);

        key.ShouldBe("s-0123456789abcdef0123456789abcdef");
        WorkspaceKey.IsValid(key).ShouldBeTrue();
        WorkspaceKey.IsScratch(key).ShouldBeTrue();

        // Control: the two kinds that were valid before are still valid, and are not scratch.
        WorkspaceKey.IsValid(WorkspaceKey.ForRoom(Run)).ShouldBeTrue();
        WorkspaceKey.IsScratch(WorkspaceKey.ForRoom(Run)).ShouldBeFalse();
        WorkspaceKey.IsValid(WorkspaceKey.ForPerson(Run, "helper")).ShouldBeTrue();
        WorkspaceKey.IsScratch(WorkspaceKey.ForPerson(Run, "helper")).ShouldBeFalse();

        // And nothing but exactly that shape: each of these is one character, one suffix or one prefix away from it.
        string?[] notKeys =
        [
            null, "", "s-",
            "s-0123456789abcdef0123456789abcde", // "s-" + 31 hex
            "s-0123456789abcdef0123456789abcdef0", // "s-" + 33 hex
            "s-0123456789abcdef0123456789abcdef/x", // "s-" + 32 hex + "/x"
            "s-0123456789abcdef0123456789abcdef\n", // "s-" + 32 hex + "\n"
            "s-0123456789abcdef0123456789abcdef-ckpt", // "s-" + 32 hex + "-ckpt"
            "s-0123456789abcdef0123456789abcdef-jules", // a scratch key has no agent
            "ckpt-s-0123456789abcdef0123456789abcdef", // "ckpt-s-" + 32 hex
            "s-0123456789ABCDEF0123456789ABCDEF", // "s-" + 32 uppercase hex
            "S-0123456789abcdef0123456789abcdef", // "S-" + 32 hex
            "../s-0123456789abcdef0123456789abcdef", // "../s-" + 32 hex
        ];
        foreach (var notKey in notKeys)
        {
            WorkspaceKey.IsValid(notKey).ShouldBeFalse($"'{notKey}' was taken for a key");
            WorkspaceKey.IsScratch(notKey).ShouldBeFalse($"'{notKey}' was taken for a scratch key");
        }
    }

    // ---- the service -----------------------------------------------------------------------------------------

    [Fact]
    public async Task a_scratch_run_is_deleted_after_it_ends_however_it_ends()
    {
        var scratch = WorkspaceKey.ForScratch(Run);
        var runner = new FakeRunner();
        var deletedWhenTheCommandRan = -1;
        runner.Answer((_, _) =>
        {
            deletedWhenTheCommandRan = runner.Deletes.Count;
            return Task.FromResult(new RunResult(0, "out", "", RunEnd.Exited, false));
        });
        await using var host = await Start(runner);
        var client = Client(host);

        var ended = await client.PostAsJsonAsync($"/v1/workspaces/{scratch}/runs", new RunRequest("true", null, 5));

        ended.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ended.Content.ReadFromJsonAsync<RunResult>())!.Stdout.ShouldBe("out");
        deletedWhenTheCommandRan.ShouldBe(0, "the workspace was deleted before its command ran");
        runner.Deletes.ShouldHaveSingleItem().ShouldBe(scratch);

        // A run that fails is deleted too.
        runner.Answer((_, _) => throw new InvalidOperationException("the engine is gone"));
        var failed = await client.PostAsJsonAsync($"/v1/workspaces/{scratch}/runs", new RunRequest("true", null, 5));
        failed.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        runner.Deletes.ToArray().ShouldBe([scratch, scratch]);
    }

    [Fact]
    public async Task an_ordinary_workspace_is_not_deleted_after_a_run()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        (await Client(host).PostAsJsonAsync($"/v1/workspaces/{WorkspaceKey.ForRoom(Run)}/runs", new RunRequest("true", null, 5)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Client(host).PostAsJsonAsync($"/v1/workspaces/{WorkspaceKey.ForPerson(Run, "helper")}/runs", new RunRequest("true", null, 5)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        runner.Runs.Count.ShouldBe(2);
        runner.Deletes.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_scratch_workspace_takes_no_checkpoint()
    {
        var scratch = WorkspaceKey.ForScratch(Run);
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        var run = await client.PostAsJsonAsync($"/v1/workspaces/{scratch}/runs", new RunRequest("true", null, 5, Ckpt));
        var write = await client.PutAsJsonAsync($"/v1/workspaces/{scratch}/files?path=f", new WriteFileRequest("x", Ckpt));
        var restore = await client.PostAsync($"/v1/workspaces/{scratch}/checkpoints/{Ckpt}/restore", null);

        foreach (var refused in new[] { run, write, restore })
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync()).ShouldContain(SandboxApi.ScratchTakesNoCheckpoint);
        }
        runner.Runs.ShouldBeEmpty("a request for a scratch checkpoint reached the runner");
        runner.Restores.ShouldBeEmpty();
        runner.Deletes.ShouldHaveSingleItem("only the refused run's workspace is deleted");

        // Control: the same three requests for an ordinary workspace reach the runner.
        var room = WorkspaceKey.ForRoom(Run);
        (await client.PostAsJsonAsync($"/v1/workspaces/{room}/runs", new RunRequest("true", null, 5, Ckpt))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PutAsJsonAsync($"/v1/workspaces/{room}/files?path=f", new WriteFileRequest("x", Ckpt))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsync($"/v1/workspaces/{room}/checkpoints/{Ckpt}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        runner.Runs.Count.ShouldBe(2);
        runner.Restores.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_scratch_run_the_service_refuses_is_deleted_too()
    {
        var scratch = WorkspaceKey.ForScratch(Run);
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        // The inputs were written; then the run is refused before it reaches the runner.
        (await client.PostAsJsonAsync($"/v1/workspaces/{scratch}/runs", new RunRequest("true", null, 0))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync($"/v1/workspaces/{scratch}/runs", new RunRequest("  ", null, 5))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync($"/v1/workspaces/{scratch}/runs", new RunRequest("true", null, 5, Ckpt))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        runner.Runs.ShouldBeEmpty();
        runner.Deletes.ToArray().ShouldBe([scratch, scratch, scratch]);

        // Control: the same refusals for an ordinary workspace delete nothing.
        var room = WorkspaceKey.ForRoom(Run);
        (await client.PostAsJsonAsync($"/v1/workspaces/{room}/runs", new RunRequest("true", null, 0))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        runner.Deletes.Count.ShouldBe(3);
    }

    [Fact]
    public async Task a_scratch_run_the_caller_abandons_is_still_deleted()
    {
        var scratch = WorkspaceKey.ForScratch(Run);
        var runner = new FakeRunner();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Answer(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null!;
        });
        await using var host = await Start(runner);
        using var abandon = new CancellationTokenSource();

        var request = Client(host).PostAsJsonAsync($"/v1/workspaces/{scratch}/runs", new RunRequest("sleep 100", null, 100), abandon.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        abandon.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => request);

        await Eventually(() => runner.Deletes.Count == 1);
        runner.Deletes.ShouldHaveSingleItem().ShouldBe(scratch);
    }

    [Fact]
    public async Task a_delete_that_fails_is_logged_and_the_run_answers_as_it_did()
    {
        var scratch = WorkspaceKey.ForScratch(Run);
        var runner = new FakeRunner();
        runner.Answer(0, "out");
        runner.OnDelete = (_, _) => throw new InvalidOperationException("engine said SECRET-DETAIL");
        var logs = new Logs();
        await using var host = await Start(runner, logs: logs);

        var response = await Client(host).PostAsJsonAsync($"/v1/workspaces/{scratch}/runs", new RunRequest("true", null, 5));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<RunResult>())!.Stdout.ShouldBe("out");
        runner.Deletes.ShouldHaveSingleItem();
        logs.Lines.ShouldContain(l => l.Contains(scratch) && l.Contains("failed") && l.Contains("InvalidOperationException"));
        logs.Lines.ShouldNotContain(l => l.Contains("SECRET-DETAIL"));
    }

    [Fact]
    public async Task a_delete_that_never_answers_is_cut_off_at_twenty_seconds_and_the_run_answers_as_it_did()
    {
        var scratch = WorkspaceKey.ForScratch(Run);
        var runner = new FakeRunner();
        runner.Answer(0, "out");
        runner.OnDelete = async (_, ct) => await Task.Delay(Timeout.Infinite, ct);
        var time = new ManualTime();
        var logs = new Logs();
        await using var host = await Start(runner, time, logs);

        var request = Client(host).PostAsJsonAsync($"/v1/workspaces/{scratch}/runs", new RunRequest("true", null, 5));
        await Eventually(() => runner.Deletes.Count == 1);
        time.Advance(TimeSpan.FromSeconds(19));
        request.IsCompleted.ShouldBeFalse("the delete was cut off before twenty seconds");
        time.Advance(TimeSpan.FromSeconds(2));

        var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<RunResult>())!.Stdout.ShouldBe("out");
        logs.Lines.ShouldContain(l => l.Contains(scratch) && l.Contains("timed out"));
    }

    private static async Task Eventually(Func<bool> done)
    {
        for (var attempt = 0; attempt < 200 && !done(); attempt++) await Task.Delay(50);
        done().ShouldBeTrue("it never happened");
    }

    /// <summary>The formatted lines the service logged.</summary>
    private sealed class Logs : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
        public IReadOnlyList<string> Lines => _lines.ToList();
        public ILogger CreateLogger(string categoryName) => new Logger(_lines);
        public void Dispose() { }

        private sealed class Logger(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{logLevel}: {formatter(state, exception)}");
        }
    }

    private static Task<IAlbaHost> Start(FakeRunner runner, TimeProvider? time = null, ILoggerProvider? logs = null)
    {
        var builder = SandboxHost.CreateBuilder([$"--Sandbox:Token={Token}", "--Sandbox:Endpoint=unix:///nowhere/podman.sock", .. SandboxEgressArgs.For()], b =>
        {
            b.Services.AddSingleton<ISandboxRunner>(runner);
            if (time is not null) b.Services.AddSingleton(time);
            b.Logging.ClearProviders();
            if (logs is not null) b.Logging.AddProvider(logs);
        });
        return AlbaHost.For(builder, SandboxHost.Configure);
    }

    private static HttpClient Client(IAlbaHost host)
    {
        var client = host.Server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
        return client;
    }
}
