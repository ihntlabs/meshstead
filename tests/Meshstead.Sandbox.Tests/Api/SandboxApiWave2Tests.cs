using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshstead.Sandbox.Tests.Api;

public sealed class SandboxApiWave2Tests : IAsyncLifetime
{
    private const string Token = "test-token-0123456789abcdef0123456789abcdef";
    private static readonly string Key = WorkspaceKey.ForPerson(Guid.NewGuid(), "jules");
    private static readonly string Ckpt = CheckpointId.ForTurn(Guid.NewGuid());

    private readonly string _root = Path.Combine(Path.GetTempPath(), "msw2-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IAlbaHost> _hosts = [];

    private string EgressDir => Path.Combine(_root, "e");
    private string WorkspacesDir => Path.Combine(_root, "w");

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(EgressDir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(EgressDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var h in _hosts) await h.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private async Task<(IAlbaHost Host, HttpClient Client)> StartFakeAsync(FakeRunner runner)
    {
        string[] args = [$"--Sandbox:Token={Token}", .. SandboxEgressArgs.For()];
        var builder = SandboxHost.CreateBuilder(
            args,
            b => b.Services.AddSingleton<ISandboxRunner>(runner));
        builder.Logging.ClearProviders();
        var host = await AlbaHost.For(builder, SandboxHost.Configure);
        _hosts.Add(host);
        var client = host.Server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return (host, client);
    }

    private async Task<HttpClient> StartContainerAsync()
    {
        var builder = SandboxHost.CreateBuilder([
            $"--Sandbox:Token={Token}",
            "--Sandbox:Backend=container",
            $"--Sandbox:EgressDirectory={EgressDir}",
            $"--Sandbox:EgressDirectoryOnHost={EgressDir}",
            $"--Sandbox:WorkspacesDirectory={WorkspacesDir}",
            $"--Sandbox:EgressToken={SandboxEgressArgs.Token}",
            "--Sandbox:EgressCore=127.0.0.1:18092",
        ]);
        builder.Logging.ClearProviders();
        var host = await AlbaHost.For(builder, SandboxHost.Configure);
        _hosts.Add(host);
        var client = host.Server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    // ---- Auth gate on new routes ----

    [Fact]
    public async Task new_wave2_routes_require_the_bearer_token()
    {
        var runner = new FakeRunner();
        var (host, _) = await StartFakeAsync(runner);
        var unauth = host.Server.CreateClient();

        Func<HttpRequestMessage>[] routes =
        [
            () => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/files/edit")
                { Content = JsonContent.Create(new EditFileRequest("a", "b")) },
            () => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/search")
                { Content = JsonContent.Create(new SearchFilesRequest(".", "hello")) },
            () => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/processes")
                { Content = JsonContent.Create(new StartProcessRequest("echo hi")) },
            () => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{Key}/processes"),
            () => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{Key}/processes/p-0123456789ab"),
            () => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/processes/p-0123456789ab/input")
                { Content = JsonContent.Create(new ProcessInputRequest("hi\n")) },
            () => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/processes/p-0123456789ab/kill"),
        ];

        foreach (var make in routes)
        {
            using var req = make();
            using var res = await unauth.SendAsync(req);
            res.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
        runner.SawAnything.ShouldBeFalse();
    }

    // ---- EditFile route via FakeRunner ----

    [Fact]
    public async Task edit_file_applies_patch_and_creates_checkpoint_only_on_write()
    {
        var runner = new FakeRunner();
        var original = "line 1\nline 2\nline 3\n";
        runner.Answer(0, $"{Encoding.UTF8.GetByteCount(original)}\n{original}");
        runner.Answer(new RunResult(0, "", "", RunEnd.Exited, false, CheckpointState.Created));
        var (_, client) = await StartFakeAsync(runner);

        var res = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/files/edit?path=app.txt",
            new EditFileRequest("line 2", "LINE TWO", ReplaceAll: false, Checkpoint: Ckpt));

        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await res.Content.ReadFromJsonAsync<EditFileResult>();
        body.ShouldNotBeNull();
        body.Outcome.ShouldBe(EditFileOutcome.Applied);
        body.Replacements.ShouldBe(1);
        body.Checkpoint.ShouldBe(CheckpointState.Created);
        body.FirstLine.ShouldBe(2);

        runner.Runs.Count.ShouldBe(2);
        var runs = runner.Runs.ToArray();
        runs[0].Checkpoint.ShouldBeNull();
        runs[1].Checkpoint.ShouldBe(Ckpt);
        runs[1].Stdin.ShouldBe("line 1\nLINE TWO\nline 3\n");
    }

    [Fact]
    public async Task edit_file_mismatch_or_ambiguous_never_writes_or_checkpoints()
    {
        var runner = new FakeRunner();
        var original = "foo bar\nfoo bar\n";
        runner.Answer(0, $"{Encoding.UTF8.GetByteCount(original)}\n{original}");
        runner.Answer(0, $"{Encoding.UTF8.GetByteCount(original)}\n{original}");
        var (_, client) = await StartFakeAsync(runner);

        // Multiple matches without replace_all
        var multi = await (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/files/edit?path=app.txt",
            new EditFileRequest("foo bar", "baz", ReplaceAll: false, Checkpoint: Ckpt))).Content.ReadFromJsonAsync<EditFileResult>();
        multi!.Outcome.ShouldBe(EditFileOutcome.MultipleMatches);
        multi.Error.ShouldNotBeNull();
        multi.Error.ShouldContain("2 occurrences");

        // Missing match
        var miss = await (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/files/edit?path=app.txt",
            new EditFileRequest("does not exist", "baz", ReplaceAll: false, Checkpoint: Ckpt))).Content.ReadFromJsonAsync<EditFileResult>();
        miss!.Outcome.ShouldBe(EditFileOutcome.NotFound);
        miss.Error.ShouldNotBeNull();
        miss.Error.ShouldContain("No exact match");

        // Only 2 read runs occurred; no write run was issued.
        runner.Runs.Count.ShouldBe(2);
        runner.Runs.ShouldAllBe(r => r.Checkpoint == null);
    }

    [Fact]
    public async Task edit_file_refuses_binary_file_and_missing_file()
    {
        var runner = new FakeRunner();
        runner.Answer(0, "4\nab\0c");
        runner.Answer(FileArgv.Missing);
        var (_, client) = await StartFakeAsync(runner);

        var binRes = await (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/files/edit?path=bin.dat",
            new EditFileRequest("ab", "cd"))).Content.ReadFromJsonAsync<EditFileResult>();
        binRes!.Outcome.ShouldBe(EditFileOutcome.Binary);

        var missRes = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/files/edit?path=nope.txt",
            new EditFileRequest("a", "b"));
        missRes.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---- SearchArgv & SearchFiles ----

    [Fact]
    public void search_argv_parses_content_and_files_modes_and_caps_results()
    {
        var req = new SearchFilesRequest("src", Pattern: "hello", MaxResults: 2);
        var stdout = "__MESHSTEAD_SEARCH_ENGINE__:rg\n./src/a.cs:10:hello world\n./src/b.cs:20:hello again\n./src/c.cs:30:extra\n";
        var parsed = SearchArgv.Parse(new RunResult(0, stdout, "", RunEnd.Exited, false), req);

        parsed.Engine.ShouldBe("rg");
        parsed.Truncated.ShouldBeTrue();
        parsed.Matches.Count.ShouldBe(2);
        parsed.Matches[0].ShouldBe(new SearchFilesMatch("src/a.cs", 10, "hello world"));
        parsed.Matches[1].ShouldBe(new SearchFilesMatch("src/b.cs", 20, "hello again"));

        var filesReq = new SearchFilesRequest(".", Pattern: null, Glob: "*.cs", MaxResults: 10);
        var filesParsed = SearchArgv.Parse(new RunResult(0, "__MESHSTEAD_SEARCH_ENGINE__:grep\n./Program.cs\n./Util.cs\n", "", RunEnd.Exited, false), filesReq);
        filesParsed.Engine.ShouldBe("grep");
        filesParsed.Truncated.ShouldBeFalse();
        filesParsed.Matches.ShouldBe([new SearchFilesMatch("Program.cs", null, null), new SearchFilesMatch("Util.cs", null, null)]);
    }

    [Fact]
    public async Task search_files_validates_inputs()
    {
        var runner = new FakeRunner();
        var (_, client) = await StartFakeAsync(runner);

        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/search", new SearchFilesRequest("../outside", "hi"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/search", new SearchFilesRequest(".", null, null))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/search", new SearchFilesRequest(".", "hi", MaxResults: 9999))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        runner.SawAnything.ShouldBeFalse();
    }

    // ---- Real ContainerSandboxRunner end-to-end verification ----

    [Fact]
    public async Task container_runner_executes_edit_file_and_search_files_end_to_end()
    {
        var client = await StartContainerAsync();

        var put = await client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=src/hello.txt",
            new WriteFileRequest("alpha\n  beta\ngamma\n  beta\n", Ckpt));
        put.StatusCode.ShouldBe(HttpStatusCode.OK);

        // Unique patch succeeds
        var edit = await (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/files/edit?path=src/hello.txt",
            new EditFileRequest("alpha\n", "ALPHA\n", ReplaceAll: false, Checkpoint: Ckpt))).Content.ReadFromJsonAsync<EditFileResult>();
        edit!.Outcome.ShouldBe(EditFileOutcome.Applied);
        edit.Replacements.ShouldBe(1);

        // ReplaceAll succeeds
        var editAll = await (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/files/edit?path=src/hello.txt",
            new EditFileRequest("  beta", "  BETA", ReplaceAll: true, Checkpoint: Ckpt))).Content.ReadFromJsonAsync<EditFileResult>();
        editAll!.Outcome.ShouldBe(EditFileOutcome.Applied);
        editAll.Replacements.ShouldBe(2);

        // Read back edited file
        var read = await client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{Key}/files?path=src/hello.txt");
        read!.Text.ShouldBe("ALPHA\n  BETA\ngamma\n  BETA\n");

        // Content search finds line numbers
        var search = await (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/search",
            new SearchFilesRequest("src", Pattern: "BETA", CaseSensitive: true))).Content.ReadFromJsonAsync<SearchFilesResult>();
        search!.Matches.Count.ShouldBe(2);
        search.Matches[0].Path.ShouldBe("src/hello.txt");
        search.Matches[0].Line.ShouldBe(2);
        search.Matches[1].Line.ShouldBe(4);

        // Glob file search finds the file
        var globSearch = await (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/search",
            new SearchFilesRequest(".", Pattern: null, Glob: "*.txt"))).Content.ReadFromJsonAsync<SearchFilesResult>();
        globSearch!.Matches.ShouldContain(m => m.Path == "src/hello.txt" && m.Line == null);
    }

    [Fact]
    public async Task container_runner_runs_persistent_background_process_with_logs_input_and_kill()
    {
        var client = await StartContainerAsync();

        // 1. Start a fast-exiting process and verify exit code is captured
        var fastRes = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/processes",
            new StartProcessRequest("echo quick-out && echo quick-err >&2 && exit 7", Name: "quick"));
        fastRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        var fast = await fastRes.Content.ReadFromJsonAsync<StartProcessResult>();
        fast.ShouldNotBeNull();

        ProcessLogsResult? fastLogs = null;
        for (var i = 0; i < 20; i++)
        {
            fastLogs = await client.GetFromJsonAsync<ProcessLogsResult>($"/v1/workspaces/{Key}/processes/{fast.Process.Id}?tail=50");
            if (fastLogs?.Process.Status != BackgroundProcessStatuses.Running) break;
            await Task.Delay(50);
        }
        fastLogs!.Process.Status.ShouldBe(BackgroundProcessStatuses.Exited);
        fastLogs.Process.ExitCode.ShouldBe(7);
        fastLogs.Stdout.ShouldContain("quick-out");
        fastLogs.Stderr.ShouldContain("quick-err");

        // 2. Start an interactive background process that reads stdin and echoes it
        var bgRes = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/processes",
            new StartProcessRequest("while IFS= read -r line; do echo \"got:$line\"; done", Name: "echo-loop"));
        bgRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        var bg = await bgRes.Content.ReadFromJsonAsync<StartProcessResult>();
        bg!.Process.Status.ShouldBe(BackgroundProcessStatuses.Running);
        bg.Process.Pid.ShouldNotBeNull();

        // Send stdin
        var inputRes = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/processes/{bg.Process.Id}/input",
            new ProcessInputRequest("hello-stdin\n"));
        inputRes.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        ProcessLogsResult? bgLogs = null;
        for (var i = 0; i < 20; i++)
        {
            bgLogs = await client.GetFromJsonAsync<ProcessLogsResult>($"/v1/workspaces/{Key}/processes/{bg.Process.Id}?tail=50");
            if (bgLogs?.Stdout.Contains("got:hello-stdin", StringComparison.Ordinal) == true) break;
            await Task.Delay(50);
        }
        bgLogs!.Stdout.ShouldContain("got:hello-stdin");

        // List shows both processes
        var listed = await client.GetFromJsonAsync<ProcessListResult>($"/v1/workspaces/{Key}/processes");
        listed!.Processes.ShouldContain(p => p.Id == bg.Process.Id && p.Name == "echo-loop");
        listed.Processes.ShouldContain(p => p.Id == fast.Process.Id && p.Name == "quick");

        // Kill stops the running process
        var killRes = await client.PostAsync($"/v1/workspaces/{Key}/processes/{bg.Process.Id}/kill", null);
        killRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        var killed = await killRes.Content.ReadFromJsonAsync<BackgroundProcessInfo>();
        killed!.Status.ShouldBe(BackgroundProcessStatuses.Killed);
    }

    [Fact]
    public async Task scratch_workspace_cannot_run_background_processes()
    {
        var runner = new FakeRunner();
        var (_, client) = await StartFakeAsync(runner);
        var scratch = WorkspaceKey.ForScratch(Guid.NewGuid());

        var res = await client.PostAsJsonAsync($"/v1/workspaces/{scratch}/processes",
            new StartProcessRequest("sleep 5"));
        res.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        runner.SawAnything.ShouldBeFalse();
    }
}
