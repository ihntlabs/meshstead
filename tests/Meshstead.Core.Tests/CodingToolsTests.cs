using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Core.Tests;

public class CodingToolsTests
{
    private static readonly PersonId Speaker = new(Guid.NewGuid());
    private static readonly OrgId Org = new(Guid.NewGuid());
    private static readonly RoomId RoomId = new(Guid.NewGuid());
    private static readonly ThreadId ThreadId = new(Guid.NewGuid());
    private static readonly TurnId TurnId = new(Guid.NewGuid());
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static TurnContext Ctx(params PersonId[] audience) => new(
        Org,
        RoomId,
        ThreadId,
        Speaker,
        audience.Length == 0 ? new HashSet<PersonId> { Speaker } : audience.ToHashSet(),
        new AgentId("jules"),
        null,
        [Initiators.Person(Speaker)],
        TurnId);

    private sealed class StubOrgSource(OrgSnapshot snapshot) : IOrgSnapshotSource
    {
        public Task<OrgSnapshot> GetAsync(OrgId orgId, CancellationToken ct) => Task.FromResult(snapshot);
        public void Invalidate(OrgId orgId) { }
    }

    private sealed class FakeSandboxClient : ISandboxClient
    {
        public Func<string, string, EditFileRequest, EditFileResult>? OnEdit { get; set; }
        public Func<string, SearchFilesRequest, SearchFilesResult>? OnSearch { get; set; }
        public Func<string, StartProcessRequest, StartProcessResult>? OnStartProcess { get; set; }
        public Func<string, ProcessListResult>? OnListProcesses { get; set; }
        public Func<string, string, int, ProcessLogsResult?>? OnGetProcess { get; set; }
        public Func<string, string, ProcessInputRequest, bool>? OnSendInput { get; set; }
        public Func<string, string, BackgroundProcessInfo?>? OnKillProcess { get; set; }

        public Task<EditFileResult> EditFileAsync(string workspace, string path, EditFileRequest request, CancellationToken ct) =>
            Task.FromResult(OnEdit!(workspace, path, request));

        public Task<SearchFilesResult> SearchFilesAsync(string workspace, SearchFilesRequest request, CancellationToken ct) =>
            Task.FromResult(OnSearch!(workspace, request));

        public Task<StartProcessResult> StartProcessAsync(string workspace, StartProcessRequest request, CancellationToken ct) =>
            Task.FromResult(OnStartProcess!(workspace, request));

        public Task<ProcessListResult> ListProcessesAsync(string workspace, CancellationToken ct) =>
            Task.FromResult(OnListProcesses!(workspace));

        public Task<ProcessLogsResult?> GetProcessAsync(string workspace, string id, int tailLines, CancellationToken ct) =>
            Task.FromResult(OnGetProcess!(workspace, id, tailLines));

        public Task<bool> SendProcessInputAsync(string workspace, string id, ProcessInputRequest request, CancellationToken ct) =>
            Task.FromResult(OnSendInput!(workspace, id, request));

        public Task<BackgroundProcessInfo?> KillProcessAsync(string workspace, string id, CancellationToken ct) =>
            Task.FromResult(OnKillProcess!(workspace, id));

        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => throw new NotImplementedException();
        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => throw new NotImplementedException();
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) => throw new NotImplementedException();
        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => throw new NotImplementedException();
        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => throw new NotImplementedException();
        public Task StopAsync(string workspace, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body));
            return answer(request);
        }
    }

    private static IServiceProvider ServicesWith(ISandboxClient sandbox, bool memberInOrg = true)
    {
        var org = new OrgSnapshot(
            Org,
            memberInOrg
                ? new Dictionary<PersonId, OrgRole> { [Speaker] = OrgRole.Member }
                : new Dictionary<PersonId, OrgRole>(),
            new Dictionary<RoomId, IReadOnlySet<PersonId>> { [RoomId] = new HashSet<PersonId> { Speaker } });

        var services = new ServiceCollection();
        services.AddSingleton(sandbox);
        services.AddSingleton<IOrgSnapshotSource>(new StubOrgSource(org));
        services.AddSingleton(new ToolCallScope { CallId = "call-1", Context = Ctx(), TurnId = TurnId.Value });
        return services.BuildServiceProvider();
    }

    // ---- EditPatch diagnostics ----

    [Fact]
    public void edit_patch_gives_clear_diagnostics_on_crlf_and_whitespace_mismatches()
    {
        var crlfFile = "line1\r\nline2\r\n";
        var crlfMiss = EditPatch.Apply(crlfFile, "f.txt", "line1\nline2", "a", false);
        crlfMiss.Kind.ShouldBe(EditFileOutcome.NotFound);
        crlfMiss.Error!.ShouldContain("CRLF vs LF");

        var indentFile = "def foo():\n    return 1\n";
        var indentMiss = EditPatch.Apply(indentFile, "f.py", "def foo():\n  return 1", "x", false);
        indentMiss.Kind.ShouldBe(EditFileOutcome.NotFound);
        indentMiss.Error!.ShouldContain("differing only in leading/trailing whitespace at line 1");
    }

    [Fact]
    public void edit_patch_requires_unique_match_unless_replace_all_is_true()
    {
        var text = "a = 1\nb = 2\na = 1\n";
        var multi = EditPatch.Apply(text, "x.py", "a = 1", "a = 9", replaceAll: false);
        multi.Kind.ShouldBe(EditFileOutcome.MultipleMatches);
        multi.Error!.ShouldContain("at lines 1, 3");

        var all = EditPatch.Apply(text, "x.py", "a = 1", "a = 9", replaceAll: true);
        all.Kind.ShouldBe(EditFileOutcome.Applied);
        all.Replacements.ShouldBe(2);
        all.UpdatedText.ShouldBe("a = 9\nb = 2\na = 9\n");
    }

    // ---- EditFileTool validation & approval ----

    [Fact]
    public async Task edit_file_tool_validates_inputs_secret_markers_and_settings_paths()
    {
        var tool = new EditFileTool();
        new ToolRegistry([tool]).All.Count.ShouldBe(1);
        ToolLimits.IsLong(tool.Definition).ShouldBeFalse();

        var services = ServicesWith(new FakeSandboxClient());
        var ctx = Ctx();

        // Normal file needs no approval
        (await tool.ApprovalNeededAsync(new ToolCall("c1", EditFileTool.Name,
            """{"path":"src/app.cs","old_text":"a","new_text":"b"}"""), ctx, services, default)).ShouldBeNull();

        // Settings file (.bashrc) requires approval
        var bashrcNeed = await tool.ApprovalNeededAsync(new ToolCall("c2", EditFileTool.Name,
            """{"path":".bashrc","old_text":"a","new_text":"b"}"""), ctx, services, default);
        bashrcNeed.ShouldNotBeNull();
        bashrcNeed.Failure.ShouldBeNull();
        bashrcNeed.Reason.ShouldContain(".bashrc");

        // Secret marker is rejected
        var masked = await tool.InvokeAsync(new ToolCall("c3", EditFileTool.Name,
            JsonSerializer.Serialize(new { path = "a.env", old_text = "x", new_text = SecretForms.Removed })), ctx, services, default);
        masked.Outcome.ShouldBe(ToolOutcome.Failed);
        masked.Content.ShouldBe(WriteFileTool.MaskedContent);

        // Identical old_text / new_text is rejected
        var same = await tool.InvokeAsync(new ToolCall("c4", EditFileTool.Name,
            """{"path":"a.txt","old_text":"same","new_text":"same"}"""), ctx, services, default);
        same.Outcome.ShouldBe(ToolOutcome.Failed);
        same.Content.ShouldContain("identical");
    }

    // ---- SearchFilesTool ----

    [Fact]
    public async Task search_files_tool_formats_matches_empty_results_and_truncation()
    {
        var sandbox = new FakeSandboxClient
        {
            OnSearch = (_, req) => req.Pattern == "none"
                ? new SearchFilesResult([], false, "rg")
                : new SearchFilesResult([
                    new SearchFilesMatch("src/a.cs", 12, "public class Foo"),
                    new SearchFilesMatch("src/b.cs", 4, "// Foo"),
                ], Truncated: true, Engine: "rg"),
        };
        var services = ServicesWith(sandbox);
        var tool = new SearchFilesTool();
        var ctx = Ctx();

        (await tool.ApprovalNeededAsync(new ToolCall("c1", SearchFilesTool.Name, """{"pattern":"Foo"}"""), ctx, services, default)).ShouldBeNull();

        var hit = await tool.InvokeAsync(new ToolCall("c1", SearchFilesTool.Name, """{"pattern":"Foo","max_results":2}"""), ctx, services, default);
        hit.Outcome.ShouldBe(ToolOutcome.Succeeded);
        hit.Content.ShouldContain("src/a.cs:12:public class Foo");
        hit.Content.ShouldContain("src/b.cs:4:// Foo");
        hit.Content.ShouldContain("showing first 2 matches");

        var empty = await tool.InvokeAsync(new ToolCall("c2", SearchFilesTool.Name, """{"pattern":"none"}"""), ctx, services, default);
        empty.Outcome.ShouldBe(ToolOutcome.Succeeded);
        empty.Content.ShouldBe("No matches found.");

        var bad = await tool.InvokeAsync(new ToolCall("c3", SearchFilesTool.Name, "{}"), ctx, services, default);
        bad.Outcome.ShouldBe(ToolOutcome.Failed);
        bad.Content.ShouldContain("pattern");
    }

    // ---- ProcessTool ----

    [Fact]
    public async Task process_tool_validates_actions_danger_checks_and_runs_list_status_input_kill()
    {
        var procId = "p-0123456789ab";
        var sandbox = new FakeSandboxClient
        {
            OnListProcesses = _ => new ProcessListResult([
                new BackgroundProcessInfo(procId, "dev", "npm run dev", 1234, BackgroundProcessStatuses.Running, null, DateTimeOffset.UtcNow, null),
            ]),
            OnGetProcess = (_, id, _) => new ProcessLogsResult(
                new BackgroundProcessInfo(id, "dev", "npm run dev", 1234, BackgroundProcessStatuses.Running, null, DateTimeOffset.UtcNow, null),
                "Listening on :5173", "", false),
            OnSendInput = (_, _, req) => req.Input == "status\n",
            OnKillProcess = (_, id) => new BackgroundProcessInfo(id, "dev", "npm run dev", 1234, BackgroundProcessStatuses.Killed, 143, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
        };
        var services = ServicesWith(sandbox);
        var tool = new ProcessTool();
        var ctx = Ctx();

        // Read-only actions need no approval
        (await tool.ApprovalNeededAsync(new ToolCall("c1", ProcessTool.Name, """{"action":"list"}"""), ctx, services, default)).ShouldBeNull();
        (await tool.ApprovalNeededAsync(new ToolCall("c2", ProcessTool.Name, $$"""{"action":"status","id":"{{procId}}"}"""), ctx, services, default)).ShouldBeNull();

        // Dangerous start command needs approval
        var danger = await tool.ApprovalNeededAsync(new ToolCall("c3", ProcessTool.Name,
            """{"action":"start","command":"rm -rf /workspace"}"""), ctx, services, default);
        danger.ShouldNotBeNull();
        danger.Reason.ShouldContain("deletes everything");

        // Secret marker in send_input is refused
        var badInput = await tool.InvokeAsync(new ToolCall("c4", ProcessTool.Name,
            JsonSerializer.Serialize(new { action = "send_input", id = procId, input = SecretForms.Removed })), ctx, services, default);
        badInput.Outcome.ShouldBe(ToolOutcome.Failed);

        var listed = await tool.InvokeAsync(new ToolCall("c5", ProcessTool.Name, """{"action":"list"}"""), ctx, services, default);
        listed.Outcome.ShouldBe(ToolOutcome.Succeeded);
        listed.Content.ShouldContain(procId);
        listed.Content.ShouldContain("status=running");

        var logs = await tool.InvokeAsync(new ToolCall("c6", ProcessTool.Name, $$"""{"action":"logs","id":"{{procId}}"}"""), ctx, services, default);
        logs.Outcome.ShouldBe(ToolOutcome.Succeeded);
        logs.Content.ShouldContain("Listening on :5173");

        var sent = await tool.InvokeAsync(new ToolCall("c7", ProcessTool.Name, $$"""{"action":"send_input","id":"{{procId}}","input":"status"}"""), ctx, services, default);
        sent.Outcome.ShouldBe(ToolOutcome.Succeeded);

        var killed = await tool.InvokeAsync(new ToolCall("c8", ProcessTool.Name, $$"""{"action":"kill","id":"{{procId}}"}"""), ctx, services, default);
        killed.Outcome.ShouldBe(ToolOutcome.Succeeded);
        killed.Content.ShouldContain("killed");
    }

    // ---- SandboxClient EditFile fallback ----

    [Fact]
    public async Task sandbox_client_edit_falls_back_when_sandbox_lacks_edit_route()
    {
        var stub = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/files/edit", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/files", StringComparison.Ordinal) && req.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new FileContent("hello world", 11, false, false), options: WebJson) };
            if (path.EndsWith("/files", StringComparison.Ordinal) && req.Method == HttpMethod.Put)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new WriteFileResult(CheckpointState.Created), options: WebJson) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new SandboxClient(
            new HttpClient(stub) { BaseAddress = new Uri("http://sandbox.test/"), Timeout = Timeout.InfiniteTimeSpan },
            Options.Create(new SandboxOptions { Url = "http://sandbox.test/", Token = new string('t', 40) }),
            TimeProvider.System);

        var res = await client.EditFileAsync("p-0123456789abcdef0123456789abcdef-jules", "a.txt",
            new EditFileRequest("world", "meshstead"), default);

        res.Outcome.ShouldBe(EditFileOutcome.Applied);
        res.Replacements.ShouldBe(1);
        res.Checkpoint.ShouldBe(CheckpointState.Created);
        stub.Requests.Count.ShouldBe(3);
    }

    // ---- Background process watch polling & completion surfacing ----

    [Fact]
    public void check_background_process_reschedules_while_running_and_publishes_completion_when_exited()
    {
        var clock = new ManualTime();
        var now = clock.GetUtcNow();
        var watch = new BackgroundProcessWatch
        {
            Id = "ws:p-0123456789ab",
            ProcessId = "p-0123456789ab",
            WorkspaceKey = "ws",
            Name = "build",
            CommandSummary = "dotnet build",
            OrgId = Org.Value,
            RoomId = RoomId.Value,
            ThreadId = ThreadId.Value,
            AgentId = "jules",
            SpeakerId = Speaker.Value,
            StartedAt = now.AddSeconds(-5),
        };

        var runningLogs = new ProcessLogsResult(
            new BackgroundProcessInfo(watch.ProcessId, "build", "dotnet build", 42, BackgroundProcessStatuses.Running, null, watch.StartedAt, null),
            "compiling...", "", false);
        var (_, runningOut) = CheckBackgroundProcessHandler.Handle(
            new CheckBackgroundProcess(watch.Id),
            watch,
            new CheckBackgroundProcessHandler.PollSnapshot(StillRunning: true, runningLogs, "", TimedOut: false),
            clock);
        watch.PollCount.ShouldBe(1);
        watch.Status.ShouldBe(BackgroundProcessWatchStatus.Watching);
        var scheduled = runningOut.ShouldHaveSingleItem().ShouldBeOfType<Wolverine.DeliveryMessage<CheckBackgroundProcess>>();
        scheduled.Message.WatchId.ShouldBe(watch.Id);

        var doneLogs = new ProcessLogsResult(
            new BackgroundProcessInfo(watch.ProcessId, "build", "dotnet build", 42, BackgroundProcessStatuses.Exited, 0, watch.StartedAt, now),
            "Build succeeded.", "", false);
        var (_, doneOut) = CheckBackgroundProcessHandler.Handle(
            new CheckBackgroundProcess(watch.Id),
            watch,
            new CheckBackgroundProcessHandler.PollSnapshot(StillRunning: false, doneLogs, "Build succeeded.", TimedOut: false),
            clock);

        watch.Status.ShouldBe(BackgroundProcessWatchStatus.Completed);
        watch.ExitCode.ShouldBe(0);
        var completed = doneOut.ShouldHaveSingleItem().ShouldBeOfType<BackgroundProcessCompleted>();
        completed.ProcessId.ShouldBe("p-0123456789ab");
        completed.ExitCode.ShouldBe(0);
        completed.OutputTail.ShouldBe("Build succeeded.");

        var notification = BackgroundProcessCompletedHandler.FormatNotification(completed);
        notification.ShouldContain("p-0123456789ab (build)");
        notification.ShouldContain("exit 0");
        notification.ShouldContain("Build succeeded.");
    }

    [Fact]
    public void background_process_handlers_use_document_session_for_optimistic_concurrency()
    {
        var loadParams = typeof(CheckBackgroundProcessHandler).GetMethod(nameof(CheckBackgroundProcessHandler.LoadAsync))!
            .GetParameters();
        loadParams.ShouldContain(p => p.ParameterType == typeof(Marten.IDocumentSession));

        var completedLoadParams = typeof(BackgroundProcessCompletedHandler).GetMethod(nameof(BackgroundProcessCompletedHandler.LoadAsync))!
            .GetParameters();
        completedLoadParams.ShouldContain(p => p.ParameterType == typeof(Marten.IDocumentSession));
    }
}
