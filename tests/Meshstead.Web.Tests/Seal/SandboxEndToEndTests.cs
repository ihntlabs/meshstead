extern alias sandbox;

using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Docker.DotNet;
using Docker.DotNet.Models;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Rooms;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Meshstead.Tools;
using Meshstead.Web.Tests.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Tracking;
using SandboxHost = sandbox::Meshstead.Sandbox.SandboxHost;

namespace Meshstead.Web.Tests.Seal;

/// <summary>
/// The real sandbox service, in-process, on this machine's rootless Podman: the deployed host builder, the runtime image
/// built from <c>deploy/sandbox-runtime.Dockerfile</c>, and a prefix of its own (<c>mstest-&lt;8 hex&gt;</c>), so nothing here
/// touches a real install's containers or volumes. <see cref="Client"/> is a real <see cref="SandboxClient"/> over its test
/// server. Every container and volume of the prefix is removed at the end. Without Podman, every test using it fails.
/// </summary>
public sealed class RealSandbox : IAsyncLifetime
{
    /// <summary>Content-addressed, and the same as the sandbox suite's for the same context (one shared helper).</summary>
    public static readonly string Image = SandboxImageBuild.Tag(Path.Combine(RepoRoot(), "deploy"));
    internal const string Token = "e2e-sandbox-token-0123456789abcdef0123456789";
    public const string NoPodman =
        "These tests need rootless Podman. Install it (Debian/Ubuntu: sudo apt install podman uidmap passt), then: systemctl --user enable --now podman.socket. On WSL, systemd must be on ([boot] systemd=true in /etc/wsl.conf).";

    private DockerClient? _docker;
    private IAlbaHost? _host;

    public string Prefix { get; } = "mstest-" + Guid.NewGuid().ToString("N")[..8];
    public ISandboxClient Client { get; private set; } = null!;
    /// <summary>The started host: a test that talks to the service directly (not through <see cref="Client"/>) uses its server.</summary>
    public IAlbaHost Host => _host ?? throw new InvalidOperationException("The real sandbox has not started.");
    /// <summary>Everything the sandbox service logged: the proxy-side sink the seal rows scan (the fixture clears no logs).</summary>
    public CapturedLogs SandboxLogs { get; } = new();
    /// <summary>The engine the sandbox runs on (a row copies a nested image into a machine with it).</summary>
    public IDockerClient Docker => _docker ?? throw new InvalidOperationException("The real sandbox has not started.");
    /// <summary>
    /// The agents' container flags the client sends (<see cref="MachineHeaderHandler"/>, as the host's own sandbox client does); unset, none
    /// is sent and every machine is made with the flag off. A row that needs the host's sets it to the host's <see cref="IMachineFlags"/>.
    /// </summary>
    public IMachineFlags? Flags { get; set; }
    /// <summary>The core's egress listener, <c>host:port</c>; unset, an address nothing listens on (every connection is a 502).</summary>
    public string? EgressCore { get; init; }

    public async ValueTask InitializeAsync()
    {
        var endpoint = FindSocket() ?? throw new InvalidOperationException(NoPodman);
        _docker = new DockerClientBuilder().WithEndpoint(new Uri(endpoint)).WithTimeout(Timeout.InfiniteTimeSpan).Build();
        try
        {
            await _docker.System.PingAsync();
        }
        catch (Exception e)
        {
            throw new InvalidOperationException(NoPodman, e);
        }
        await SandboxImageBuild.EnsureAsync(_docker, Path.Combine(RepoRoot(), "deploy"));

        var builder = SandboxHost.CreateBuilder(HostArgs(Prefix, endpoint, core: EgressCore));
        builder.Logging.ClearProviders().AddProvider(SandboxLogs);
        _host = await AlbaHost.For(builder, SandboxHost.Configure);

        var http = new HttpClient(new MachineHeaderHandler(new FlagsOf(this)) { InnerHandler = _host.Server.CreateHandler() })
        {
            BaseAddress = _host.Server.BaseAddress,
        };
        // The client's own deadlines are the only ones (SandboxClient's contract); its base address ends in a slash.
        http.Timeout = Timeout.InfiniteTimeSpan;
        Client = new SandboxClient(http, Options.Create(new SandboxOptions { Url = http.BaseAddress!.ToString(), Token = Token }), TimeProvider.System);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_host is not null) await _host.DisposeAsync();
        }
        finally
        {
            // Whatever the host's shutdown did: the prefix's containers and volumes always go, and a leak fails the run.
            if (_docker is not null)
            {
                try { await RemoveAllAsync(_docker, Prefix); }
                finally { _docker.Dispose(); }
            }
        }
    }

    /// <summary>
    /// Removes every container and volume whose name starts with the prefix. A container already gone is fine; any other
    /// failure, and any volume that can't be removed, is collected and thrown at the end, after everything has been tried.
    /// </summary>
    private static async Task RemoveAllAsync(DockerClient docker, string prefix)
    {
        var failures = new List<string>();
        var containers = await docker.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        foreach (var c in containers.Where(c => c.Names.Any(n => n.TrimStart('/').StartsWith(prefix + "-", StringComparison.Ordinal))))
            try { await docker.Containers.RemoveContainerAsync(c.ID, new ContainerRemoveParameters { Force = true }); }
            catch (DockerContainerNotFoundException) { }
            catch (Exception e) { failures.Add($"container {c.Names.FirstOrDefault()}: {e.GetType().Name}"); }
        var volumes = await docker.Volumes.ListAsync(new VolumesListParameters());
        foreach (var v in (volumes.Volumes ?? []).Where(v => v.Name.StartsWith(prefix + "-", StringComparison.Ordinal)))
            try { await docker.Volumes.RemoveAsync(v.Name, force: true); }
            catch (Exception e) { failures.Add($"volume {v.Name}: {e.GetType().Name}"); }
        if (failures.Count > 0)
            throw new InvalidOperationException($"Left on Podman after the end-to-end tests ({prefix}): {string.Join("; ", failures)}");
    }

    /// <summary>
    /// The host's startup arguments: the suite's own image and a prefix of its own, and the containers backend chosen
    /// explicitly - the seal runs the engine backend whatever this machine's microVM checks say, and a host started any
    /// other way must not be able to fall back to the installation defaults (see ProtocolFiveHostGuardTests). Shared with
    /// that guard, which reads the same arguments without starting anything.
    /// </summary>
    internal static string[] HostArgs(string prefix, string endpoint, string? core = null) =>
        [$"--Sandbox:Token={Token}", $"--Sandbox:Endpoint={endpoint}", $"--Sandbox:Image={Image}",
         $"--Sandbox:Backend={SandboxSettings.BackendContainers}", $"--Sandbox:Prefix={prefix}", .. SandboxEgressArgs.For(core: core)];

    /// <summary>Whatever <see cref="Flags"/> is at the time of each request.</summary>
    private sealed class FlagsOf(RealSandbox sandbox) : IMachineFlags
    {
        public Task<bool?> ForKeyAsync(string key, CancellationToken ct) => sandbox.Flags?.ForKeyAsync(key, ct) ?? Task.FromResult<bool?>(null);
    }

    /// <summary>As the seal suite finds it: <c>MESHSTEAD_TEST_PODMAN</c>, else the user's own Podman socket.</summary>
    internal static string? FindSocket()
    {
        var configured = Environment.GetEnvironmentVariable("MESHSTEAD_TEST_PODMAN");
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrWhiteSpace(runtime)) return null;
        var path = Path.Combine(runtime, "podman", "podman.sock");
        return File.Exists(path) ? "unix://" + path : null;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>
/// The roadmap's "done when" for the sandbox, end to end: a person's message, the echo provider's <c>!tool</c> call, the
/// core's tools, approvals, undo and artifacts, and the real sandbox service on real Podman underneath. In the fixture Jeff
/// is the admin and Amanda a member; each has a private room with jules, and the family room holds both.
/// </summary>
[Collection("meshstead")]
public class SandboxEndToEndTests(MeshsteadFixture f, RealSandbox real) : IClassFixture<RealSandbox>, IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        f.Sandbox.Use(real.Client);
    }

    public async ValueTask DisposeAsync() => await f.ResetAsync();

    private static readonly string[] AgentTools = ["terminal", "write_file", "read_file", "list_files", "artifact_read", "share_file"];

    /// <summary>Long enough for a first container to start on a loaded host; the 75 s command passes its own.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(90);

    /// <summary>The Network line of a command that made no connection, the line right after its exit line.</summary>
    private const string NoNetwork = "\nNetwork: no connections.";

    private sealed record Said(string Reply, List<object> Turn)
    {
        public ToolCallCompleted Tool => Turn.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
    }

    private sealed record People(Family Fam, Guid AmandaThread)
    {
        public Guid Jeff => Fam.Jeff;
        public Guid Amanda => Fam.Amanda;
        public Guid JeffThread => Fam.PJThread;
        public Guid Room => Fam.GThread;
    }

    private async Task<People> PeopleAsync()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: AgentTools);
        var pa = await f.PrivateRoomAsync(fam.Amanda);
        return new People(fam, await f.StartThreadAsync(fam.Amanda, pa));
    }

    private static string Tool(string name, object args) => $"!tool {name} {JsonSerializer.Serialize(args)}";

    /// <summary>
    /// <paramref name="person"/> says <paramref name="text"/> and everything it sets going finishes. Returns the agent's
    /// latest message in the thread (empty when the turn posted none, as a turn waiting on a card) and the turn's events.
    /// </summary>
    private async Task<Said> SayAsync(Guid person, Guid thread, string text, TimeSpan? wait = null)
    {
        await f.Host.TrackActivity().Timeout(wait ?? Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); })));
        return await LatestAsync(thread);
    }

    private async Task<Said> LatestAsync(Guid thread)
    {
        var events = await f.ThreadEventsAsync(thread);
        var turn = events.OfType<TurnStarted>().Last().TurnId;
        var mine = events.Where(e => e is ITurnEvent t && t.TurnId == turn).ToList();
        var replies = await f.AgentMessagesAsync(thread);
        var reply = mine.OfType<TurnCompleted>().Any() && replies.Count > 0 ? replies[^1].Text : "";
        return new Said(reply, mine);
    }

    private static Guid TurnOf(Said said) => said.Turn.OfType<TurnStarted>().Single().TurnId;

    /// <summary>The names <c>list_files</c> shows for the workspace's top folder, one a line.</summary>
    private async Task<string> ListAsync(Guid person, Guid thread, string prefix = "")
    {
        var said = await SayAsync(person, thread, prefix + Tool("list_files", new { }));
        said.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, said.Tool.Content);
        return said.Tool.Content;
    }

    private async Task WriteAsync(Guid person, Guid thread, string path, string content, string prefix = "")
    {
        var said = await SayAsync(person, thread, prefix + Tool("write_file", new { path, content }));
        said.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, said.Tool.Content);
    }

    private async Task<Said> RunAsync(Guid person, Guid thread, string command, TimeSpan? wait = null) =>
        await SayAsync(person, thread, Tool("terminal", new { command }), wait);

    private static void ShouldList(string listing, string name) =>
        listing.Split('\n').ShouldContain(l => Regex.IsMatch(l, $@"(^|\s){Regex.Escape(name)}(\s|$)"), listing);

    private static void ShouldNotList(string listing, string name) =>
        listing.Split('\n').ShouldNotContain(l => Regex.IsMatch(l, $@"(^|\s){Regex.Escape(name)}(\s|$)"), listing);

    private async Task<(int Status, string Body)> DecideAsync(Guid person, Guid thread, ApprovalRequested card, string? mode = null)
    {
        var status = 0;
        var body = "";
        var url = $"/api/threads/{thread}/approvals/{card.TurnId}/{card.CallId}/grant" + (mode is null ? "" : $"?mode={mode}");
        await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url(url); s.IgnoreStatusCode(); });
            status = r.Context.Response.StatusCode;
            body = await r.ReadAsTextAsync();
        }));
        return (status, body);
    }

    private async Task<int> UndoAsync(Guid person, Guid thread, Guid turn, string verb)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/threads/{thread}/checkpoints/{turn}/{verb}"); s.IgnoreStatusCode(); });
        return r.Context.Response.StatusCode;
    }

    private async Task<List<PendingApproval>> PendingAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!.PendingApprovals.Values.ToList();
    }

    [Fact]
    public async Task amanda_builds_and_runs_a_script_in_her_own_workspace()
    {
        var p = await PeopleAsync();

        await WriteAsync(p.Amanda, p.AmandaThread, "hello.py", "print(6*7)");
        var ran = await RunAsync(p.Amanda, p.AmandaThread, "python3 hello.py");

        ran.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, ran.Tool.Content);
        ran.Tool.Content.ShouldBe("exit 0" + NoNetwork + "\n42");
        ran.Reply.ShouldContain("42");
    }

    [Fact]
    public async Task jeff_cannot_see_amandas_script()
    {
        var p = await PeopleAsync();
        await WriteAsync(p.Amanda, p.AmandaThread, "hello.py", "print(6*7)");
        ShouldList(await ListAsync(p.Amanda, p.AmandaThread), "hello.py");

        var listed = await SayAsync(p.Jeff, p.JeffThread, Tool("list_files", new { }));
        var read = await SayAsync(p.Jeff, p.JeffThread, Tool("read_file", new { path = "hello.py" }));

        listed.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, listed.Tool.Content);
        listed.Reply.ShouldNotContain("hello.py");
        listed.Tool.Content.ShouldNotContain("hello.py");
        read.Tool.Outcome.ShouldBe(ToolOutcome.Failed, read.Tool.Content);
        read.Reply.ShouldNotContain("print(6*7)");
    }

    [Fact]
    public async Task the_family_room_has_its_own_workspace()
    {
        var p = await PeopleAsync();

        await WriteAsync(p.Jeff, p.Room, "plan.txt", "picnic on saturday", prefix: "@jules ");
        var read = await SayAsync(p.Amanda, p.Room, "@jules " + Tool("read_file", new { path = "plan.txt" }));

        read.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, read.Tool.Content);
        read.Reply.ShouldContain("picnic on saturday");
        ShouldList(await ListAsync(p.Jeff, p.Room, "@jules "), "plan.txt");
        ShouldNotList(await ListAsync(p.Jeff, p.JeffThread), "plan.txt");
        ShouldNotList(await ListAsync(p.Amanda, p.AmandaThread), "plan.txt");
    }

    [Fact]
    public async Task a_cron_style_script_runs_as_written()
    {
        var p = await PeopleAsync();
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "cron", "inbox_digest.py"));
        await WriteAsync(p.Jeff, p.JeffThread, "inbox_digest.py", script);
        await WriteAsync(p.Jeff, p.JeffThread, "inbox/a.txt", "Dentist on Tuesday\nat 9");
        await WriteAsync(p.Jeff, p.JeffThread, "inbox/b.txt", "Gas bill\n");
        // Byte for byte: the workspace's copy hashes as the file in TestData does.
        var expected = Convert.ToHexStringLower(SHA256.HashData(
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "cron", "inbox_digest.py"))));
        (await RunAsync(p.Jeff, p.JeffThread, "sha256sum inbox_digest.py")).Tool.Content.ShouldBe("exit 0" + NoNetwork + $"\n{expected}  inbox_digest.py");

        var first = await RunAsync(p.Jeff, p.JeffThread, "python3 inbox_digest.py");

        var (exit, said) = Output(first.Tool);
        exit.ShouldBe("exit 0", first.Tool.Content);
        var wake = JsonDocument.Parse(said).RootElement;
        wake.GetProperty("wake").GetBoolean().ShouldBeTrue();
        wake.GetProperty("count").GetInt32().ShouldBe(2);
        wake.GetProperty("hash").GetString()!.ShouldMatch("^[0-9a-f]{64}$");
        var digest = await SayAsync(p.Jeff, p.JeffThread, Tool("read_file", new { path = "out/digest.json" }));
        digest.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, digest.Tool.Content);
        var json = JsonDocument.Parse(digest.Tool.Content[..(digest.Tool.Content.LastIndexOf('}') + 1)]).RootElement;
        json.GetProperty("count").GetInt32().ShouldBe(2);
        json.GetProperty("subjects").EnumerateArray().Select(s => s.GetString()).ShouldBe(["Dentist on Tuesday", "Gas bill"]);

        var second = await RunAsync(p.Jeff, p.JeffThread, "python3 inbox_digest.py");
        var again = JsonDocument.Parse(Output(second.Tool).Stdout).RootElement;
        again.GetProperty("wake").GetBoolean().ShouldBeFalse();
        again.GetProperty("hash").GetString().ShouldBe(wake.GetProperty("hash").GetString());

        (await RunAsync(p.Jeff, p.JeffThread, "rm -r inbox")).Tool.Content.ShouldStartWith("exit 0");
        var missing = await RunAsync(p.Jeff, p.JeffThread, "python3 inbox_digest.py");
        missing.Tool.Content.ShouldBe("exit 2" + NoNetwork + "\n[stderr]\ninbox/ is missing");
    }

    /// <summary>A terminal result's first line (the exit) and the one line of stdout after it.</summary>
    private static (string Exit, string Stdout) Output(ToolCallCompleted tool)
    {
        var lines = tool.Content.Split('\n');
        lines.Length.ShouldBe(3, tool.Content);
        lines[1].ShouldBe(NoNetwork[1..]);
        return (lines[0], lines[2]);
    }

    [Fact]
    public async Task a_turns_changes_can_be_undone_and_redone_for_real()
    {
        var p = await PeopleAsync();
        await WriteAsync(p.Amanda, p.AmandaThread, "keep.txt", "keep me");

        var wrecked = await RunAsync(p.Amanda, p.AmandaThread, "rm keep.txt && echo gone > new.txt && chmod 000 new.txt");
        wrecked.Tool.Content.ShouldBe("exit 0" + NoNetwork);
        var turn = TurnOf(wrecked);
        var before = await ListAsync(p.Amanda, p.AmandaThread);
        ShouldList(before, "new.txt");
        ShouldNotList(before, "keep.txt");

        (await UndoAsync(p.Amanda, p.AmandaThread, turn, "undo")).ShouldBe(204);
        var undone = await ListAsync(p.Amanda, p.AmandaThread);
        ShouldList(undone, "keep.txt");
        ShouldNotList(undone, "new.txt");

        (await UndoAsync(p.Amanda, p.AmandaThread, turn, "redo")).ShouldBe(204);
        var redone = await ListAsync(p.Amanda, p.AmandaThread);
        ShouldList(redone, "new.txt");
        ShouldNotList(redone, "keep.txt");
        // Put back as it was taken: still unreadable.
        (await RunAsync(p.Amanda, p.AmandaThread, "stat -c %a new.txt")).Tool.Content.ShouldBe("exit 0" + NoNetwork + "\n0");
    }

    [Fact]
    public async Task a_command_longer_than_the_old_minute_finishes()
    {
        var p = await PeopleAsync();

        var ran = await RunAsync(p.Jeff, p.JeffThread, "sleep 75; echo done", wait: TimeSpan.FromSeconds(180));

        ran.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, ran.Tool.Content);
        ran.Tool.Content.ShouldBe("exit 0" + NoNetwork + "\ndone");
        ran.Reply.ShouldContain("done");
        (await f.ThreadEventsAsync(p.JeffThread)).OfType<TurnFailed>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_path_named_like_an_option_deletes_nothing()
    {
        var p = await PeopleAsync();
        await WriteAsync(p.Jeff, p.JeffThread, "a.txt", "one");
        await WriteAsync(p.Jeff, p.JeffThread, "b.txt", "two");
        // A folder really named "-delete": without it the sandbox's script stops at "no such folder" before find runs,
        // and neither the path rule nor the "./" before a path would be tested.
        (await RunAsync(p.Jeff, p.JeffThread, "mkdir -- -delete")).Tool.Content.ShouldBe("exit 0" + NoNetwork);

        var asked = await SayAsync(p.Jeff, p.JeffThread, Tool("list_files", new { path = "-delete" }));

        asked.Tool.Outcome.ShouldBe(ToolOutcome.Failed, asked.Tool.Content);
        var listing = await ListAsync(p.Jeff, p.JeffThread);
        ShouldList(listing, "a.txt");
        ShouldList(listing, "b.txt");
        ShouldList(listing, "-delete/");
    }

    [Fact]
    public async Task a_dangerous_command_waits_and_then_runs()
    {
        var p = await PeopleAsync();
        await WriteAsync(p.Amanda, p.AmandaThread, "notes.txt", "important");

        var asked = await RunAsync(p.Amanda, p.AmandaThread, "rm -rf ./*");

        var card = asked.Turn.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        asked.Turn.OfType<ToolCallCompleted>().ShouldBeEmpty("it waits for a person");
        ShouldList(await ListAsync(p.Amanda, p.AmandaThread), "notes.txt");
        (await PendingAsync(p.AmandaThread)).ShouldHaveSingleItem();

        (await DecideAsync(p.Amanda, p.AmandaThread, card)).Status.ShouldBe(204);

        var ran = (await f.ThreadEventsAsync(p.AmandaThread)).OfType<ToolCallCompleted>().Last(c => c.CallId == card.CallId && c.TurnId == card.TurnId);
        ran.Outcome.ShouldBe(ToolOutcome.Succeeded, ran.Content);
        (await ListAsync(p.Amanda, p.AmandaThread)).ShouldBe("(empty)");

        (await UndoAsync(p.Amanda, p.AmandaThread, card.TurnId, "undo")).ShouldBe(204);
        ShouldList(await ListAsync(p.Amanda, p.AmandaThread), "notes.txt");
        (await SayAsync(p.Amanda, p.AmandaThread, Tool("read_file", new { path = "notes.txt" }))).Tool.Content.ShouldContain("important");
    }

    [Fact]
    public async Task always_allow_then_no_card_then_revoked()
    {
        var p = await PeopleAsync();
        const string command = "git init -q . && git -c user.name=t -c user.email=t@example.org commit --allow-empty -qm x && git reset --hard";

        var asked = await RunAsync(p.Amanda, p.AmandaThread, command);
        var card = asked.Turn.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        card.StandingKey.ShouldNotBeNull("this card offers always");
        (await DecideAsync(p.Amanda, p.AmandaThread, card, mode: "always")).Status.ShouldBe(204);
        var first = (await f.ThreadEventsAsync(p.AmandaThread)).OfType<ToolCallCompleted>().Last(c => c.TurnId == card.TurnId);
        first.Outcome.ShouldBe(ToolOutcome.Succeeded, first.Content);
        first.Content.ShouldStartWith("exit 0");

        var next = await RunAsync(p.Amanda, p.AmandaThread, command);
        next.Turn.OfType<ApprovalDecided>().ShouldHaveSingleItem().Mode.ShouldBe(ApprovalModes.StandingRule);
        next.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, next.Tool.Content);
        next.Tool.Content.ShouldStartWith("exit 0");
        next.Turn.OfType<TurnCompleted>().ShouldHaveSingleItem();
        (await PendingAsync(p.AmandaThread)).ShouldBeEmpty();

        var rule = StandingApprovals.IdFor(p.Amanda, card.Tool, card.Target, card.StandingKey);
        var revoked = await f.Host.Scenario(s => { s.AsPerson(p.Amanda); s.Delete.Url($"/api/me/standing-approvals/{rule}"); s.IgnoreStatusCode(); });
        revoked.Context.Response.StatusCode.ShouldBe(204);

        var after = await RunAsync(p.Amanda, p.AmandaThread, command);
        after.Turn.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        after.Turn.OfType<ApprovalDecided>().ShouldBeEmpty();
        after.Turn.OfType<ToolCallCompleted>().ShouldBeEmpty();
        (await PendingAsync(p.AmandaThread)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_long_output_is_kept_as_an_artifact_and_read_back()
    {
        var p = await PeopleAsync();

        var ran = await RunAsync(p.Jeff, p.JeffThread, "seq 1 20000");

        ran.Tool.Truncated.ShouldBeTrue();
        var notice = Regex.Match(ran.Reply, @"All [\d,]+ characters are saved as artifact (\S+)\.\]");
        notice.Success.ShouldBeTrue(ran.Reply[^300..]);
        var id = notice.Groups[1].Value;
        ran.Reply.ShouldNotContain("\n20000");

        var page = await SayAsync(p.Jeff, p.JeffThread, Tool("artifact_read", new { id, offset = 100000 }));

        page.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, page.Tool.Content);
        // The page starts where the offset falls, inside a line: its first line is part of a number.
        var numbers = page.Tool.Content.Split('\n').Skip(1).Where(l => int.TryParse(l, out _)).Select(int.Parse).ToList();
        numbers.ShouldNotBeEmpty(page.Tool.Content[..200]);
        numbers.Min().ShouldBeGreaterThan(17000);
        numbers.Max().ShouldBe(20000);
        page.Reply.ShouldContain("\n20000");
        page.Tool.Content.ShouldContain("[characters 100000–");
    }

    [Fact]
    public async Task share_file_through_the_real_sandbox_refuses_a_link_and_shares_a_png()
    {
        var p = await PeopleAsync();
        // A PNG's first bytes and more, a link to it, and a folder link to the folder it is in.
        var made = await RunAsync(p.Jeff, p.JeffThread,
            "mkdir -p outputs && python3 -c \"import sys; sys.stdout.buffer.write(bytes([137,80,78,71,13,10,26,10]) + bytes(range(256)) * 8)\" > outputs/plot.png"
            + " && ln -s plot.png outputs/link.png && ln -s . outputs/self && sha256sum outputs/plot.png");
        made.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, made.Tool.Content);
        var expected = Regex.Match(made.Tool.Content, "[0-9a-f]{64}").Value;
        expected.Length.ShouldBe(64, made.Tool.Content);

        var link = await SayAsync(p.Jeff, p.JeffThread, Tool("share_file", new { path = "outputs/link.png" }));
        var through = await SayAsync(p.Jeff, p.JeffThread, Tool("share_file", new { path = "outputs/self/plot.png" }));

        foreach (var refused in new[] { link, through })
        {
            refused.Tool.Outcome.ShouldBe(ToolOutcome.Failed, refused.Tool.Content);
            refused.Tool.Content.ShouldContain(ExportProblems.IsALink);
        }
        (await f.ThreadEventsAsync(p.JeffThread)).OfType<TurnPartAdded>().ShouldBeEmpty();

        var shared = await SayAsync(p.Jeff, p.JeffThread, Tool("share_file", new { path = "outputs/plot.png", title = "My plot" }));

        shared.Tool.Outcome.ShouldBe(ToolOutcome.Succeeded, shared.Tool.Content);
        shared.Tool.Content.ShouldBe("Shared as 'My plot'. It shows in the chat; don't link it.");
        var part = (await f.ThreadEventsAsync(p.JeffThread)).OfType<TurnPartAdded>().ShouldHaveSingleItem();
        part.Scope.ShouldBe($"person:{p.Jeff}");
        await using var stored = (await f.Host.Services.GetRequiredService<IArtifactFileStore>()
            .OpenReadAsync(p.JeffThread, part.PartId, default)).ShouldNotBeNull();
        using var copy = new MemoryStream();
        await stored.CopyToAsync(copy);
        // The bytes in the chat are the workspace's own, byte for byte, and read as a PNG.
        copy.Length.ShouldBe(8 + 256 * 8);
        Convert.ToHexStringLower(SHA256.HashData(copy.ToArray())).ShouldBe(expected);
        FilePartData.TryParse(part.DataJson).ShouldNotBeNull().MediaType.ShouldBe("image/png");
        // Nothing is left of the two refusals: the one shared file is all the chat holds.
        Directory.GetFiles(Path.Combine(f.ArtifactsRoot, p.JeffThread.ToString("N"))).ShouldHaveSingleItem();
    }
}
