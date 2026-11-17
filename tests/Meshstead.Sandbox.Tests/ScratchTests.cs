// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Net;
using System.Net.Http.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Tests.Api;
using Meshstead.Sandbox.Protocol;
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

    /// <summary>Reads the file it was given, lists the network interfaces it can see, then tries to open a connection to a public address.</summary>
    private const string ReadThenDial =
        "cat input/1.txt; echo; ls /sys/class/net | paste -sd,; " +
        "if timeout 3 bash -c 'exec 3<>/dev/tcp/93.184.216.34/80' 2>/dev/null; then echo online; else echo offline; fi";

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

        var result = await Run(client, scratch, ReadThenDial);

        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("page text\nlo\noffline\n");
        result.Checkpoint.ShouldBe(CheckpointState.None);
        (await ContainersOf(scratch)).ShouldBeEmpty("the scratch workspace's container outlived its run");
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, scratch))).ShouldBeFalse("the scratch workspace's files outlived its run");
        (await VolumeExists(SandboxNames.CheckpointVolume(_prefix, scratch))).ShouldBeFalse();

        // Control: the same steps in an ordinary workspace leave its container and its files where they were.
        (await Write(client, kept, "page text")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Run(client, kept, ReadThenDial)).Stdout.ShouldBe("page text\nlo\noffline\n");
        (await ContainersOf(kept)).ShouldHaveSingleItem();
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, kept))).ShouldBeTrue();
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
        WorkspaceKey.IsValid(WorkspaceKey.ForPerson(Run, "jules")).ShouldBeTrue();
        WorkspaceKey.IsScratch(WorkspaceKey.ForPerson(Run, "jules")).ShouldBeFalse();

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
        (await Client(host).PostAsJsonAsync($"/v1/workspaces/{WorkspaceKey.ForPerson(Run, "jules")}/runs", new RunRequest("true", null, 5)))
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
        runner.SawAnything.ShouldBeFalse("a request for a scratch checkpoint reached the runner");

        // Control: the same three requests for an ordinary workspace reach the runner.
        var room = WorkspaceKey.ForRoom(Run);
        (await client.PostAsJsonAsync($"/v1/workspaces/{room}/runs", new RunRequest("true", null, 5, Ckpt))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PutAsJsonAsync($"/v1/workspaces/{room}/files?path=f", new WriteFileRequest("x", Ckpt))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsync($"/v1/workspaces/{room}/checkpoints/{Ckpt}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        runner.Runs.Count.ShouldBe(2);
        runner.Restores.ShouldHaveSingleItem();
    }

    private static Task<IAlbaHost> Start(FakeRunner runner)
    {
        var builder = SandboxHost.CreateBuilder([$"--Sandbox:Token={Token}", "--Sandbox:Endpoint=unix:///nowhere/podman.sock"], b =>
        {
            b.Services.AddSingleton<ISandboxRunner>(runner);
            b.Logging.ClearProviders();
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
