using System.Security.Cryptography;
using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <c>share_file</c> through the host, with <see cref="FakeSandbox"/> as the sandbox: a file in the workspace's
/// <c>outputs/</c> folder is copied into the chat's own store and shows as a part. The tool, not the sandbox, decides the
/// path rule, the limits, the guest rule and what is left on disk when a copy goes wrong.
/// </summary>
[Collection("meshstead")]
public class ShareFileTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["share_file", "write_file", "read_file"];

    private FakeSandbox Sandbox => f.Sandbox;
    private ArtifactSettings Limits => f.Host.Services.GetRequiredService<ArtifactSettings>();

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private async Task<Guid> OrgAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!.OrgId;
    }

    private static string JeffsKey(Family fam) => WorkspaceKey.ForPerson(fam.Jeff, "jules");

    private static string Share(string path, string? title = null) =>
        title is null ? JsonSerializer.Serialize(new { path }) : JsonSerializer.Serialize(new { path, title });

    /// <summary>A call by Jeff, alone in his private room: his own workspace.</summary>
    private async Task<ExecuteTool> PrivateAsync(Family fam, string args, Guid? turn = null, string callId = "c1", int budgetSeconds = 210)
    {
        var t = turn ?? Guid.NewGuid();
        return new ExecuteTool(fam.PJThread, t, 1, new ToolCall(callId, "share_file", args),
            new TurnContextWire(await OrgAsync(fam.PJThread), fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", t),
            DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: budgetSeconds);
    }

    /// <summary>A call by Jeff in the family room: the room's workspace, with Gus listening when <paramref name="guest"/>.</summary>
    private async Task<ExecuteTool> RoomAsync(Family fam, string args, bool guest)
    {
        var t = Guid.NewGuid();
        Guid[] audience = guest ? [fam.Jeff, fam.Amanda, fam.Gus] : [fam.Jeff, fam.Amanda];
        return new ExecuteTool(fam.GThread, t, 1, new ToolCall("c1", "share_file", args),
            new TurnContextWire(await OrgAsync(fam.GThread), fam.G, fam.GThread, fam.Jeff, [.. audience], "jules", t),
            DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: 210, AudienceHasGuest: guest);
    }

    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool cmd)
    {
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .Where(m => m is ToolExecuted or ToolApprovalNeeded).Distinct().ShouldHaveSingleItem().ShouldBeOfType<ToolExecuted>();
    }

    private void Put(string workspace, string path, byte[] bytes)
    {
        if (!Sandbox.Bytes.TryGetValue(workspace, out var files)) Sandbox.Bytes[workspace] = files = new();
        files[path] = bytes;
    }

    /// <summary>Bytes that start as a PNG does and run to <paramref name="length"/>, so each size is its own content.</summary>
    private static byte[] Png(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        return bytes;
    }

    /// <summary>Every file the store holds for the thread: shared files and any half-written one.</summary>
    private string[] OnDisk(Guid thread)
    {
        var folder = Path.Combine(f.ArtifactsRoot, thread.ToString("N"));
        return Directory.Exists(folder) ? Directory.GetFiles(folder) : [];
    }

    /// <summary>Nothing on disk for the thread, allowing a tool that was given up on a moment to clean up after itself.</summary>
    private async Task ShouldLeaveNothingAsync(Guid thread)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (OnDisk(thread).Length > 0 && DateTime.UtcNow < until) await Task.Delay(50);
        OnDisk(thread).ShouldBeEmpty();
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static FilePartData DataOf(ToolExecuted done) =>
        FilePartData.TryParse(done.Parts.ShouldNotBeNull().ShouldHaveSingleItem().DataJson).ShouldNotBeNull();

    private static void ShowsNothing(ToolExecuted done, string? path = null) => (done.Parts ?? []).ShouldBeEmpty(path);

    private static string Shared(string title) => $"Shared as '{title}'. It shows in the chat; don't link it.";

    private async Task<(ChatArtifact Artifact, FilePartData Data, Family Fam)> SharedHtmlAsync(string path, string? title)
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), path, System.Text.Encoding.UTF8.GetBytes("<h1>Headlines</h1>\n"));
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "share_file", Share(path, title))]), new FakeStep("here it is"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules share it");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var done = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Succeeded, done.Content);
        var part = events.OfType<TurnPartAdded>().ShouldHaveSingleItem();
        var data = FilePartData.TryParse(part.DataJson).ShouldNotBeNull();
        await using var q = f.Query();
        var artifact = (await q.LoadAsync<ChatArtifact>(part.PartId)).ShouldNotBeNull();
        return (artifact, data, fam);
    }

    [Fact]
    public async Task a_titled_html_file_keeps_its_extension_beside_the_title()
    {
        const string title = "Headlines \u2014 Tuesday 17 November 2026";

        var (artifact, data, fam) = await SharedHtmlAsync("outputs/headlines-2026-11-17.html", title);

        artifact.Title.ShouldBe(title);
        artifact.FileExtension.ShouldBe("html");
        data.FileExtension.ShouldBe("html");
        // HTML is still never rendered: text, shown as plain text.
        artifact.MediaType.ShouldBe("text/plain");
        artifact.Display.ShouldBe("text");
        ArtifactFileNames.DownloadName(artifact.Title, artifact.FileExtension).ShouldBe(title + ".html");

        // And the download itself, from the share to the header.
        var r = await f.FetchAsync(fam.Jeff, artifact.ThreadId, artifact.Id);
        r.Status().ShouldBe(200);
        r.Context.Response.Headers.ContentDisposition.ToString()
            .ShouldBe("attachment; filename*=UTF-8''" + Uri.EscapeDataString(title + ".html"));
    }

    [Fact]
    public async Task an_untitled_file_is_named_by_its_file_and_the_extension_is_not_doubled()
    {
        var (artifact, _, _) = await SharedHtmlAsync("outputs/Page.HTML", null);

        artifact.Title.ShouldBe("Page.HTML");
        artifact.FileExtension.ShouldBe("html");
        ArtifactFileNames.DownloadName(artifact.Title, artifact.FileExtension).ShouldBe("Page.HTML");
    }

    [Fact]
    public async Task a_title_that_already_ends_in_the_extension_is_not_doubled_in_any_case()
    {
        var (artifact, _, _) = await SharedHtmlAsync("outputs/x.html", "Front Page.HtMl");

        artifact.Title.ShouldBe("Front Page.HtMl");
        artifact.FileExtension.ShouldBe("html");
        ArtifactFileNames.DownloadName(artifact.Title, artifact.FileExtension).ShouldBe("Front Page.HtMl");
    }

    [Theory]
    [InlineData("outputs/Makefile")]
    [InlineData("outputs/.env")]
    [InlineData("outputs/report.")]
    [InlineData("outputs/x.abcdefghijk")]
    [InlineData("outputs/x.h\u00E9")]
    [InlineData("outputs/x.ht\u200Bml")]
    public async Task a_file_without_a_plain_extension_keeps_none(string path)
    {
        var (artifact, data, _) = await SharedHtmlAsync(path, "A page");

        artifact.FileExtension.ShouldBeNull();
        data.FileExtension.ShouldBeNull();
        ArtifactFileNames.DownloadName(artifact.Title, artifact.FileExtension).ShouldBe("A page");
    }

    [Fact]
    public async Task a_file_in_outputs_is_shared_and_shows_as_a_part()
    {
        var fam = await FamilyAsync();
        var png = Png(2_000);
        Put(JeffsKey(fam), "outputs/plot.png", png);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "share_file", Share("outputs/plot.png"))]), new FakeStep("here it is"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules plot it");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var done = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Succeeded, done.Content);
        done.Content.ShouldBe(Shared("plot.png"));
        var part = events.OfType<TurnPartAdded>().ShouldHaveSingleItem();
        part.Kind.ShouldBe(TurnPartKinds.File);
        part.Scope.ShouldBe($"person:{fam.Jeff}");
        await using var q = f.Query();
        var artifact = (await q.LoadAsync<ChatArtifact>(part.PartId)).ShouldNotBeNull();
        artifact.Title.ShouldBe("plot.png");
        artifact.Size.ShouldBe(png.Length);
        artifact.Sha256.ShouldBe(Sha(png));
        artifact.ProvenanceBy.ShouldBe("workspace");
        // The bytes on disk are the export's, byte for byte.
        await using var stored = (await f.Host.Services.GetRequiredService<IArtifactFileStore>()
            .OpenReadAsync(fam.PJThread, part.PartId, default)).ShouldNotBeNull();
        using var copy = new MemoryStream();
        await stored.CopyToAsync(copy);
        copy.ToArray().ShouldBe(png);
        OnDisk(fam.PJThread).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_file_outside_outputs_is_not_shared()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        Put(key, "notes.txt", "private notes"u8.ToArray());
        Put(key, "outputs/notes.txt", "meant to be shared"u8.ToArray());

        const string OnlyOutputs = "Only files in outputs/ can be shared. Save the file there first, then share outputs/<name>.";
        var cases = new (string Path, string Answer)[]
        {
            ("notes.txt", OnlyOutputs),
            ("./notes.txt", OnlyOutputs),
            ("outputs", OnlyOutputs),
            ("Outputs/notes.txt", OnlyOutputs),
            ("../outputs/notes.txt", "The path can't go above the workspace."),
            ("outputs/../notes.txt", "The path can't go above the workspace."),
            ("/outputs/notes.txt", "The path must be inside the workspace: give it without a leading slash."),
            ("outputs\\notes.txt", "The path has a character that isn't allowed."),
        };
        foreach (var (path, answer) in cases)
        {
            var refused = await ExecutedAsync(await PrivateAsync(fam, Share(path)));
            refused.Outcome.ShouldBe(ToolOutcome.Failed, path);
            refused.Content.ShouldBe(answer, path);
            ShowsNothing(refused, path);
        }

        // Not one of them reached the sandbox, and nothing was kept.
        Sandbox.ExportCalls.ShouldBeEmpty();
        OnDisk(fam.PJThread).ShouldBeEmpty();

        // Control: the same name under outputs/ is shared, and what is copied is that file, not the one beside outputs/.
        var shared = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/notes.txt")));
        shared.Outcome.ShouldBe(ToolOutcome.Succeeded, shared.Content);
        Sandbox.ExportCalls.ShouldBe([(key, "notes.txt", Limits.MaxFileBytes)]);
        DataOf(shared).Sha256.ShouldBe(Sha("meant to be shared"u8.ToArray()));
    }

    [Fact]
    public async Task a_link_in_outputs_is_not_shared()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        Put(key, "outputs/secret-target.txt", "what the link points at"u8.ToArray());
        Put(key, "outputs/link.txt", "what the link points at"u8.ToArray());
        Put(key, "outputs/real.txt", "an ordinary file"u8.ToArray());
        Sandbox.Links.Add((key, "outputs/link.txt"));

        var refused = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/link.txt")));

        refused.Outcome.ShouldBe(ToolOutcome.Failed);
        refused.Content.ShouldBe($"{SandboxClient.Refused} {ExportProblems.IsALink}");
        ShowsNothing(refused);
        OnDisk(fam.PJThread).ShouldBeEmpty();

        // Control: a regular file beside the link is shared.
        var shared = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/real.txt")));
        shared.Outcome.ShouldBe(ToolOutcome.Succeeded, shared.Content);
        shared.Content.ShouldBe(Shared("real.txt"));
        OnDisk(fam.PJThread).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_shared_file_survives_its_workspace_being_reset()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        var png = Png(3_000);
        // The turn writes first, so it has an undo point; then it shares a file from outputs/.
        var turn = Guid.NewGuid();
        (await f.CallAsync(fam.PJThread, fam.Jeff, [fam.Jeff], turn, "write_file",
            JsonSerializer.Serialize(new { path = "outputs/draft.txt", content = "draft" }), "w1")).Outcome.ShouldBe(ToolOutcome.Succeeded);
        Put(key, "outputs/plot.png", png);
        var done = await f.CallAsync(fam.PJThread, fam.Jeff, [fam.Jeff], turn, "share_file", Share("outputs/plot.png"), "s1");
        done.Outcome.ShouldBe(ToolOutcome.Succeeded, done.Content);
        var shared = DataOf(done);

        // The workspace loses the file, and the turn that made it is undone.
        Sandbox.Bytes.Clear();
        (await f.UndoAsync(fam.Jeff, fam.PJThread, turn)).Status.ShouldBe(204);
        Sandbox.Files[key].ShouldNotContainKey("outputs/draft.txt");

        await using var stored = (await f.Host.Services.GetRequiredService<IArtifactFileStore>()
            .OpenReadAsync(fam.PJThread, shared.ArtifactId, default)).ShouldNotBeNull();
        using var all = new MemoryStream();
        await stored.CopyToAsync(all);
        all.ToArray().ShouldBe(png);
        Sha(all.ToArray()).ShouldBe(shared.Sha256);
    }

    [Fact]
    public async Task a_file_of_exactly_the_limit_is_shared()
    {
        var fam = await FamilyAsync();
        Limits.MaxFileBytes = 1_000;
        Put(JeffsKey(fam), "outputs/edge.bin", Png(1_000));

        var done = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/edge.bin")));

        done.Outcome.ShouldBe(ToolOutcome.Succeeded, done.Content);
        DataOf(done).Size.ShouldBe(1_000);
        Sandbox.ExportCalls.ShouldHaveSingleItem().MaxBytes.ShouldBe(1_000);
    }

    [Fact]
    public async Task one_byte_over_the_limit_is_not_and_says_which()
    {
        var fam = await FamilyAsync();
        Limits.MaxFileBytes = 1_000;
        Put(JeffsKey(fam), "outputs/edge.bin", Png(1_001));

        var refused = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/edge.bin")));

        refused.Outcome.ShouldBe(ToolOutcome.Failed);
        refused.Content.ShouldBe("The file is larger than 1000 bytes, the most one shared file may be.");
        ShowsNothing(refused);
        OnDisk(fam.PJThread).ShouldBeEmpty();
        // The sandbox was asked for no more than the limit.
        Sandbox.ExportCalls.ShouldHaveSingleItem().MaxBytes.ShouldBe(1_000);
    }

    [Fact]
    public async Task the_tenth_file_in_a_reply_is_shared_and_the_eleventh_is_not()
    {
        var fam = await FamilyAsync();
        var steps = new List<FakeStep>();
        for (var i = 1; i <= 11; i++)
        {
            Put(JeffsKey(fam), $"outputs/f{i}.txt", [(byte)i]);
            steps.Add(new FakeStep(Calls: [new FakeCall($"c{i}", "share_file", Share($"outputs/f{i}.txt"))]));
        }
        steps.Add(new FakeStep("that is all"));
        f.Model.Script([.. steps]);

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules share them all");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var calls = events.OfType<ToolCallCompleted>().ToList();
        calls.Count.ShouldBe(11);
        calls.Take(10).ShouldAllBe(c => c.Outcome == ToolOutcome.Succeeded);
        calls[9].Content.ShouldBe(Shared("f10.txt"));
        calls[10].Outcome.ShouldBe(ToolOutcome.Failed);
        calls[10].Content.ShouldBe("This reply has already shared 10 files, the most one reply may share.");
        events.OfType<TurnPartAdded>().Count().ShouldBe(10);
        OnDisk(fam.PJThread).Length.ShouldBe(10);
        // The eleventh never reached the sandbox.
        Sandbox.ExportCalls.Count.ShouldBe(10);
    }

    private async Task SeedPartAsync(Guid thread, Guid turn, long size, Guid owner)
    {
        var id = ArtifactIds.New();
        var data = new FilePartData(id, "old.bin", "application/octet-stream", size, new string('a', 64), FileDisplay.Download, Source: false,
            FileProvenance.Workspace());
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, new TurnPartAdded(turn, 1, id, TurnPartKinds.File, TurnPartKinds.FileVersion, "call_0", "File: old.bin",
            data.ToJson(), $"person:{owner}", [], [], false, DateTimeOffset.UtcNow));
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task a_file_that_would_take_the_thread_over_500_mb_is_not_shared()
    {
        var fam = await FamilyAsync();
        // The cap is lowered to 5 KB and 4 KB is held already (another reply's), so 1 KB is what is left.
        Limits.MaxThreadBytes = 5_120;
        await SeedPartAsync(fam.PJThread, Guid.NewGuid(), 4_096, fam.Jeff);
        var key = JeffsKey(fam);
        Put(key, "outputs/fits.bin", Png(1_024));
        Put(key, "outputs/over.bin", Png(1_025));

        var refused = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/over.bin")));

        refused.Outcome.ShouldBe(ToolOutcome.Failed);
        refused.Content.ShouldBe("This conversation already holds 5 KB of shared files, the most it may hold.");
        // The sandbox was asked for what the thread has room for, not the file limit.
        Sandbox.ExportCalls.ShouldBe([(key, "over.bin", 1_024)]);
        OnDisk(fam.PJThread).ShouldBeEmpty();

        // Control: a file that fills the thread exactly is shared.
        var fits = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/fits.bin")));
        fits.Outcome.ShouldBe(ToolOutcome.Succeeded, fits.Content);
    }

    [Fact]
    public async Task a_thread_that_is_full_shares_nothing_and_does_not_ask_the_sandbox()
    {
        var fam = await FamilyAsync();
        Limits.MaxThreadBytes = 5_120;
        await SeedPartAsync(fam.PJThread, Guid.NewGuid(), 5_120, fam.Jeff);
        Put(JeffsKey(fam), "outputs/a.bin", Png(10));

        var refused = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/a.bin")));

        refused.Outcome.ShouldBe(ToolOutcome.Failed);
        refused.Content.ShouldBe("This conversation already holds 5 KB of shared files, the most it may hold.");
        Sandbox.ExportCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_sandbox_failure_mid_copy_shares_nothing()
    {
        var fam = await FamilyAsync();
        var body = Png(4_000);
        Put(JeffsKey(fam), "outputs/big.png", body);
        Sandbox.WrapExport = _ => new FlakyStream(body[..1_024], _ => throw new IOException("the connection was reset"));

        var failed = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/big.png")));

        failed.Outcome.ShouldBe(ToolOutcome.Failed);
        failed.Content.ShouldBe(ShareFileTool.CopyFailedText);
        ShowsNothing(failed);
        // No file, and no half of one.
        OnDisk(fam.PJThread).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_copy_that_stalls_is_given_up_on_and_leaves_nothing()
    {
        var fam = await FamilyAsync();
        var body = Png(4_000);
        Put(JeffsKey(fam), "outputs/big.png", body);
        Sandbox.WrapExport = _ => new FlakyStream(body[..1_024], async token => await Task.Delay(Timeout.Infinite, token));

        // The call's budget is one second: the tool's own timeout, as the host applies it, ends the stalled read.
        var failed = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/big.png"), budgetSeconds: 1));

        failed.Outcome.ShouldBe(ToolOutcome.Failed);
        ShowsNothing(failed);
        // The tool is stopped, not left waiting: its half-written file goes.
        await ShouldLeaveNothingAsync(fam.PJThread);
    }

    [Fact]
    public async Task a_body_shorter_than_the_size_the_sandbox_gave_is_not_shared()
    {
        var fam = await FamilyAsync();
        var body = Png(4_000);
        Put(JeffsKey(fam), "outputs/big.png", body);
        // The sandbox says 4,000 bytes and sends 3,500, then ends cleanly.
        Sandbox.WrapExport = _ => new MemoryStream(body[..3_500]);

        var failed = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/big.png")));

        failed.Outcome.ShouldBe(ToolOutcome.Failed);
        failed.Content.ShouldBe(ShareFileTool.CopyFailedText);
        OnDisk(fam.PJThread).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_body_longer_than_the_size_the_sandbox_gave_is_not_shared()
    {
        var fam = await FamilyAsync();
        var body = Png(4_000);
        Put(JeffsKey(fam), "outputs/big.png", body);
        Sandbox.WrapExport = _ => new MemoryStream([.. body, .. new byte[500]]);

        var failed = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/big.png")));

        failed.Outcome.ShouldBe(ToolOutcome.Failed);
        failed.Content.ShouldBe(ShareFileTool.CopyFailedText);
        OnDisk(fam.PJThread).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_export_larger_than_the_limit_it_was_given_is_not_kept()
    {
        var fam = await FamilyAsync();
        Limits.MaxFileBytes = 1_000;
        // A sandbox that ignores the most it was asked for.
        Sandbox.Use(new IgnoresTheMost(Png(2_000)));

        var refused = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/big.png")));

        refused.Outcome.ShouldBe(ToolOutcome.Failed);
        refused.Content.ShouldBe("The file is larger than 1000 bytes, the most one shared file may be.");
        OnDisk(fam.PJThread).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_guest_cannot_share_what_they_may_not_use()
    {
        var fam = await FamilyAsync();
        var key = WorkspaceKey.ForRoom(fam.G);
        Put(key, "outputs/plan.txt", "the plan"u8.ToArray());
        // The room's files were written while no guest was in the room.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new WorkspaceTaint { Id = key, Tags = ["work"], WrittenWithoutGuest = true });
            await session.SaveChangesAsync();
        }

        var refused = await ExecutedAsync(await RoomAsync(fam, Share("outputs/plan.txt"), guest: true));

        refused.Outcome.ShouldBe(ToolOutcome.Failed);
        refused.Content.ShouldBe(Workspaces.GuestText);
        ShowsNothing(refused);
        // Refused before the sandbox was asked.
        Sandbox.ExportCalls.ShouldBeEmpty();
        OnDisk(fam.GThread).ShouldBeEmpty();

        // Control: the same file with no guest listening is shared, for the workspace's audience.
        var shared = await ExecutedAsync(await RoomAsync(fam, Share("outputs/plan.txt"), guest: false));
        shared.Outcome.ShouldBe(ToolOutcome.Succeeded, shared.Content);
        shared.Scope.ShouldBe($"room:{fam.G}");
        shared.Tags.ShouldBe(["work"]);
    }

    [Fact]
    public async Task a_file_from_a_workspace_written_without_a_guest_is_marked_so()
    {
        var fam = await FamilyAsync();
        var key = WorkspaceKey.ForRoom(fam.G);
        Put(key, "outputs/plan.txt", "the plan"u8.ToArray());
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new WorkspaceTaint { Id = key, Tags = [], WrittenWithoutGuest = true });
            await session.SaveChangesAsync();
        }

        // No guest is listening, so it is shared, room-scoped; the part carries the mark, so a guest added later is not shown it.
        var marked = await ExecutedAsync(await RoomAsync(fam, Share("outputs/plan.txt"), guest: false));
        marked.Outcome.ShouldBe(ToolOutcome.Succeeded, marked.Content);
        marked.Scope.ShouldBe($"room:{fam.G}");
        marked.Parts.ShouldNotBeNull().ShouldHaveSingleItem().WrittenWithoutGuest.ShouldBeTrue();

        // Control: a workspace a guest was in when it was written shares unmarked.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var taint = (await session.LoadAsync<WorkspaceTaint>(key)).ShouldNotBeNull();
            taint.WrittenWithoutGuest = false;
            session.Store(taint);
            await session.SaveChangesAsync();
        }
        var unmarked = await ExecutedAsync(await RoomAsync(fam, Share("outputs/plan.txt"), guest: true));
        unmarked.Outcome.ShouldBe(ToolOutcome.Succeeded, unmarked.Content);
        unmarked.Parts.ShouldNotBeNull().ShouldHaveSingleItem().WrittenWithoutGuest.ShouldBeFalse();
    }

    [Fact]
    public async Task a_write_without_a_guest_landing_during_the_copy_keeps_the_file_from_a_guest_and_deletes_it()
    {
        var fam = await FamilyAsync();
        var key = WorkspaceKey.ForRoom(fam.G);
        Put(key, "outputs/plan.txt", "the plan"u8.ToArray());
        // Another turn, with no guest listening, writes into the room's workspace while the file is being copied.
        Sandbox.WrapExport = stream =>
        {
            using var scope = f.Host.Services.CreateScope();
            var call = scope.ServiceProvider.GetRequiredService<ToolCallScope>();
            call.SourceTags = [];
            call.AudienceHasGuest = false;
            Workspaces.TaintAsync(new Workspace(key, Scope.Room(new RoomId(fam.G))), scope.ServiceProvider, default).GetAwaiter().GetResult();
            return stream;
        };

        var refused = await ExecutedAsync(await RoomAsync(fam, Share("outputs/plan.txt"), guest: true));

        refused.Outcome.ShouldBe(ToolOutcome.Failed);
        refused.Content.ShouldBe(Workspaces.GuestText);
        ShowsNothing(refused);
        OnDisk(fam.GThread).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_title_argument_is_cleaned_and_defaults_to_the_name()
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "outputs/charts/q3.png", Png(500));

        var named = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/charts/q3.png", "  Q3/results\u202E.png\n")));
        var unnamed = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/charts/q3.png")));
        var blank = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/charts/q3.png", " \u200B ")));
        var notText = await ExecutedAsync(await PrivateAsync(fam, """{"path":"outputs/charts/q3.png","title":42,"workspace":"other"}"""));

        named.Content.ShouldBe(Shared("Q3-results.png"));
        DataOf(named).Title.ShouldBe("Q3-results.png");
        unnamed.Content.ShouldBe(Shared("q3.png"));
        DataOf(unnamed).Title.ShouldBe("q3.png");
        blank.Content.ShouldBe(Shared("q3.png"));
        notText.Content.ShouldBe(Shared("q3.png"));
        // The title is not part of what the sandbox is asked.
        Sandbox.ExportCalls.ShouldAllBe(c => c.Path == "charts/q3.png" && c.Workspace == JeffsKey(fam));
    }

    [Fact]
    public async Task a_missing_file_a_missing_path_and_an_unreachable_sandbox_each_say_so()
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "outputs/here.txt", "x"u8.ToArray());

        var missing = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/missing.png")));
        var noPath = await ExecutedAsync(await PrivateAsync(fam, "{}"));
        Sandbox.Down = true;
        var down = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/here.txt")));

        missing.Outcome.ShouldBe(ToolOutcome.Failed);
        missing.Content.ShouldBe("There is no file at outputs/missing.png.");
        noPath.Content.ShouldBe("Give the path of the file in \"path\".");
        down.Outcome.ShouldBe(ToolOutcome.Failed);
        down.Content.ShouldBe(FakeSandbox.Unavailable);
        OnDisk(fam.PJThread).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_part_is_for_exactly_who_may_see_the_workspace()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        Put(key, "outputs/a.txt", "x"u8.ToArray());
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new WorkspaceTaint { Id = key, Tags = ["work"], WrittenWithoutGuest = false });
            await session.SaveChangesAsync();
        }

        var shared = await ExecutedAsync(await PrivateAsync(fam, Share("outputs/a.txt")));

        shared.Outcome.ShouldBe(ToolOutcome.Succeeded, shared.Content);
        shared.Scope.ShouldBe($"person:{fam.Jeff}");
        shared.Tags.ShouldBe(["work"]);
    }

    /// <summary>A body that gives its first bytes and then does <paramref name="then"/>: fail, or stall until it is cancelled.</summary>
    private sealed class FlakyStream(byte[] head, Func<CancellationToken, Task> then) : Stream
    {
        private int _sent;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent < head.Length)
            {
                var n = Math.Min(buffer.Length, head.Length - _sent);
                head.AsMemory(_sent, n).CopyTo(buffer);
                _sent += n;
                return n;
            }
            await then(cancellationToken);
            return 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A sandbox whose export is always these bytes, whatever most it was asked for. It does nothing else.</summary>
    private sealed class IgnoresTheMost(byte[] bytes) : ISandboxClient
    {
        public Task<SandboxExport?> ExportAsync(string workspace, string pathInOutputs, long maxBytes, CancellationToken ct) =>
            Task.FromResult<SandboxExport?>(new SandboxExport(new MemoryStream(bytes), bytes.Length, new NoOwner()));

        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task StopAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) => throw new NotSupportedException();

        private sealed class NoOwner : IDisposable
        {
            public void Dispose() { }
        }
    }
}
