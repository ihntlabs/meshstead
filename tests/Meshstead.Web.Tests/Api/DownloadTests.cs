using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Lifecycle;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// "What will be lost" and "Download everything": the counts and the zip follow the same rule, so neither shows or holds a file,
/// a list or a workspace the requester could not read in the chat itself. The zip is streamed to the response and never stored.
/// </summary>
[Collection("meshstead")]
public class DownloadTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// An org: an admin who owns the room, Amanda and Ben (members), Gus (a guest), and an admin who is in no room. A shared room
    /// with all four in it, and two chats.
    /// </summary>
    private sealed record Org(Guid Id, Guid Admin, Guid Amanda, Guid Ben, Guid Gus, Guid Outsider, Guid Room, Guid First, Guid Second)
    {
        public string Key => WorkspaceKey.ForRoom(Room);
    }

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var amanda = (await f.AddPersonAsync(admin, "Amanda")).PersonId;
        var ben = (await f.AddPersonAsync(admin, "Ben")).PersonId;
        var gus = (await f.AddPersonAsync(admin, "Gus", OrgRole.Guest)).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider admin", OrgRole.Admin)).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(admin, "Room", [admin, amanda, ben, gus], ["jules"]);
        var first = await f.StartThreadAsync(admin, room, "First chat");
        var second = await f.StartThreadAsync(admin, room, "Second chat");
        return new Org(await f.OrgOfAsync(admin), admin, amanda, ben, gus, outsider, room, first, second);
    }

    private static readonly byte[] WorkspaceZip = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7 % 251))];

    private async Task<(int Status, string? ContentType, string? Disposition, byte[] Body)> GetAsync(Guid person, string url)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.IgnoreStatusCode(); });
        var body = r.Context.Response.Body;
        if (body.CanSeek) body.Position = 0;
        using var copy = new MemoryStream();
        await body.CopyToAsync(copy);
        var headers = r.Context.Response.Headers;
        return (r.Status(), headers.ContentType.ToString(), headers.ContentDisposition.ToString(), copy.ToArray());
    }

    private static Dictionary<string, byte[]> Entries(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var s = e.Open();
            using var copy = new MemoryStream();
            s.CopyTo(copy);
            return copy.ToArray();
        });
    }

    private async Task<Dictionary<string, byte[]>> ZipOfAsync(Guid person, string url)
    {
        var (status, contentType, _, body) = await GetAsync(person, url);
        status.ShouldBe(200);
        contentType.ShouldBe("application/zip");
        return Entries(body);
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private sealed record Loss(int Chats, int SharedFiles, long SharedBytes, string Workspace, long? WorkspaceFiles, long? WorkspaceBytes, int BackupDays, bool OffBoxCopy);

    private async Task<Loss> LossAsync(Guid person, string url)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.StatusCodeShouldBe(200); });
        return JsonSerializer.Deserialize<Loss>(await r.ReadAsTextAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private async Task<int> StatusAsync(Guid person, string url) => (await GetAsync(person, url)).Status;

    /// <summary>Marks a list as written when no guest was listening (what a turn with no guest in it does).</summary>
    private async Task WriteWithoutGuestAsync(Guid list)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var l = (await session.LoadAsync<SharedList>(list))!;
        l.WrittenWithoutGuest = true;
        session.Store(l);
        await session.SaveChangesAsync();
    }

    private async Task TagRuleAsync(Guid admin, params Guid[] onlyTo) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new[] { new { tag = "work", visibleOnlyTo = onlyTo } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    /// <summary>Marks the room's workspace as holding what a "work" turn read, as a changing call would.</summary>
    private async Task TaintAsync(string key)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Insert(new WorkspaceTaint { Id = key, Tags = ["work"], WrittenWithoutGuest = true });
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task the_download_zip_follows_no_link_and_holds_the_workspace_and_shared_files()
    {
        var org = await OrgAsync();
        var scope = $"room:{org.Room}";
        await f.SeedFileAsync(org.First, scope, SeedFile.Text("alpha", "a1.txt"));
        await f.SeedFileAsync(org.First, scope, SeedFile.Text("beta", "a2.txt"));
        await f.SeedFileAsync(org.Second, scope, SeedFile.Text("gamma", "b1.txt"));
        var list = await f.SeedListAsync(org.Id, scope, "Groceries", org.Admin, "milk", "eggs");
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var l = (await session.LoadAsync<SharedList>(list.Id))!;
            l.Items[1].Done = true;
            session.Store(l);
            await session.SaveChangesAsync();
        }
        f.Sandbox.Zips[org.Key] = WorkspaceZip;

        var (status, contentType, disposition, body) = await GetAsync(org.Amanda, $"/api/rooms/{org.Room}/download");

        status.ShouldBe(200);
        contentType.ShouldBe("application/zip");
        disposition.ShouldStartWith("attachment");
        disposition.ShouldContain("room.zip");
        var entries = Entries(body);
        entries.Keys.Order(StringComparer.Ordinal).ShouldBe(
        [
            "chats/01 First chat/a1.txt",
            "chats/01 First chat/a2.txt",
            "chats/02 Second chat/b1.txt",
            "lists/Groceries.md",
            "workspace.zip",
        ]);
        Text(entries["chats/01 First chat/a1.txt"]).ShouldBe("alpha");
        Text(entries["chats/01 First chat/a2.txt"]).ShouldBe("beta");
        Text(entries["chats/02 Second chat/b1.txt"]).ShouldBe("gamma");
        Text(entries["lists/Groceries.md"]).ShouldBe("# Groceries\n- [ ] milk\n- [x] eggs\n");
        entries["workspace.zip"].ShouldBe(WorkspaceZip);
        f.Sandbox.ZipsAsked.ShouldBe([org.Key]);
    }

    [Fact]
    public async Task the_zip_holds_only_what_the_requester_may_see()
    {
        var org = await OrgAsync();
        var scope = $"room:{org.Room}";
        var marker = Guid.NewGuid().ToString("N");
        await TagRuleAsync(org.Admin, org.Ben);
        await f.SeedFileAsync(org.First, scope, SeedFile.Text("for everybody", "everyone.txt"));
        await f.SeedFileAsync(org.First, $"person:{org.Ben}", SeedFile.Text($"BEN-ONLY-{marker}", $"ben-only-{marker}.txt"));
        await f.SeedFileAsync(org.Second, scope, SeedFile.Text($"WORK-{marker}", $"work-{marker}.txt"), tags: ["work"]);
        await f.SeedListAsync(org.Id, scope, "Open list", org.Admin, "anyone may read this");
        var quiet = await f.SeedListAsync(org.Id, scope, $"Quiet {marker}", org.Admin, $"QUIET-{marker}");
        await WriteWithoutGuestAsync(quiet.Id);

        // The guest is on neither the person-scoped file nor the tag rule, and the quiet list was written with no guest listening.
        var guest = await GetAsync(org.Gus, $"/api/rooms/{org.Room}/download");
        guest.Status.ShouldBe(200);
        var seen = Entries(guest.Body);
        seen.Keys.Order(StringComparer.Ordinal).ShouldBe(["chats/01 First chat/everyone.txt", "lists/Open list.md"]);
        var everything = string.Concat(seen.Keys) + string.Concat(seen.Values.Select(Text)) + Latin1(guest.Body);
        everything.ShouldNotContain(marker);

        // Amanda is a member on neither the person-scoped file nor the tag rule, but the quiet list is hers.
        var amanda = Entries((await GetAsync(org.Amanda, $"/api/rooms/{org.Room}/download")).Body);
        amanda.Keys.ShouldContain($"lists/Quiet {marker}.md");
        amanda.Keys.ShouldNotContain(k => k.Contains("ben-only") || k.Contains("work-"));

        // Control: Ben, whom the file was shared with and who is on the rule, gets all of them.
        var ben = Entries((await GetAsync(org.Ben, $"/api/rooms/{org.Room}/download")).Body);
        ben.Keys.Order(StringComparer.Ordinal).ShouldBe(
        [
            "chats/01 First chat/ben-only-" + marker + ".txt",
            "chats/01 First chat/everyone.txt",
            "chats/02 Second chat/work-" + marker + ".txt",
            "lists/Open list.md",
            "lists/Quiet " + marker + ".md",
            "workspace.zip",
        ]);
        Text(ben[$"chats/01 First chat/ben-only-{marker}.txt"]).ShouldBe($"BEN-ONLY-{marker}");
        Text(ben[$"chats/02 Second chat/work-{marker}.txt"]).ShouldBe($"WORK-{marker}");
    }

    private static string Latin1(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    [Fact]
    public async Task a_requester_who_may_not_read_the_workspace_gets_no_workspace_zip()
    {
        var org = await OrgAsync();
        await TagRuleAsync(org.Admin, org.Ben);
        await TaintAsync(org.Key);
        f.Sandbox.Zips[org.Key] = WorkspaceZip;

        foreach (var person in new[] { org.Amanda, org.Gus })
        {
            var entries = await ZipOfAsync(person, $"/api/rooms/{org.Room}/download");
            entries.Keys.ShouldNotContain("workspace.zip");
            entries.Keys.ShouldNotContain("WORKSPACE-NOT-INCLUDED.txt", "a workspace the requester may not read is not mentioned at all");
        }
        f.Sandbox.ZipsAsked.ShouldBeEmpty("a workspace nobody asked may read is not asked for");

        // Control: a member on the rule gets it.
        var ben = await ZipOfAsync(org.Ben, $"/api/rooms/{org.Room}/download");
        ben["workspace.zip"].ShouldBe(WorkspaceZip);
        f.Sandbox.ZipsAsked.ShouldBe([org.Key]);
    }

    [Fact]
    public async Task counts_cover_only_what_the_requester_may_see()
    {
        var org = await OrgAsync();
        var scope = $"room:{org.Room}";
        await TagRuleAsync(org.Admin, org.Ben);
        await TaintAsync(org.Key);
        await f.SeedFileAsync(org.First, scope, SeedFile.Text("12345", "everyone.txt"));
        await f.SeedFileAsync(org.First, $"person:{org.Ben}", SeedFile.Text("1234567", "ben-only.txt"));
        await f.SeedFileAsync(org.Second, scope, SeedFile.Text("123456789", "work.txt"), tags: ["work"]);
        f.Sandbox.Usage[org.Key] = new WorkspaceUsage(214, 38_000_000, false);

        var ben = await LossAsync(org.Ben, $"/api/rooms/{org.Room}/loss");
        ben.ShouldBe(new Loss(2, 3, 21, "known", 214, 38_000_000, 14, false));

        var amanda = await LossAsync(org.Amanda, $"/api/rooms/{org.Room}/loss");
        amanda.ShouldBe(new Loss(2, 1, 5, "hidden", null, null, 14, false));
        var gus = await LossAsync(org.Gus, $"/api/rooms/{org.Room}/loss");
        gus.ShouldBe(amanda);
        f.Sandbox.UsageAsked.ShouldBe([org.Key], "only Ben's count asked the sandbox: a workspace that is hidden is not measured");
    }

    [Fact]
    public async Task counts_say_unknown_when_the_sandbox_cannot_answer()
    {
        var org = await OrgAsync();
        var url = $"/api/rooms/{org.Room}/loss";
        f.Sandbox.Usage[org.Key] = new WorkspaceUsage(7, 700, false);

        // Control: a sandbox that answers.
        (await LossAsync(org.Amanda, url)).ShouldBe(new Loss(2, 0, 0, "known", 7, 700, 14, false));

        f.Sandbox.Down = true;
        (await LossAsync(org.Amanda, url)).ShouldBe(new Loss(2, 0, 0, "unknown", null, null, 14, false));
        f.Sandbox.Down = false;

        f.Sandbox.Protocol = 1; // a sandbox from before the usage route
        (await LossAsync(org.Amanda, url)).ShouldBe(new Loss(2, 0, 0, "unknown", null, null, 14, false));
        f.Sandbox.Protocol = SandboxProtocol.Current;

        f.Sandbox.Usage[org.Key] = new WorkspaceUsage(7, 700, true); // the count was cut: a floor, not the whole
        (await LossAsync(org.Amanda, url)).ShouldBe(new Loss(2, 0, 0, "unknown", null, null, 14, false));
    }

    [Fact]
    public async Task a_workspace_over_two_gib_is_too_large_and_the_shared_files_still_download()
    {
        var org = await OrgAsync();
        await f.SeedFileAsync(org.First, $"room:{org.Room}", SeedFile.Text("alpha", "a1.txt"));
        f.Sandbox.Usage[org.Key] = new WorkspaceUsage(900, 3L * 1_073_741_824, false);

        (await LossAsync(org.Amanda, $"/api/rooms/{org.Room}/loss")).ShouldBe(new Loss(2, 1, 5, "tooLarge", 900, 3L * 1_073_741_824, 14, false));

        var withoutWorkspace = await ZipOfAsync(org.Amanda, $"/api/rooms/{org.Room}/download?workspace=false");
        withoutWorkspace.Keys.ShouldBe(["chats/01 First chat/a1.txt"]);
        Text(withoutWorkspace["chats/01 First chat/a1.txt"]).ShouldBe("alpha");

        // Asked for, the zip says why the workspace is not in it, and the files are.
        var asked = await ZipOfAsync(org.Amanda, $"/api/rooms/{org.Room}/download");
        asked.Keys.Order(StringComparer.Ordinal).ShouldBe(["WORKSPACE-NOT-INCLUDED.txt", "chats/01 First chat/a1.txt"]);
        Text(asked["WORKSPACE-NOT-INCLUDED.txt"]).ShouldBe("The workspace is too large to download here.");
    }

    [Fact]
    public async Task a_workspace_that_cannot_be_reached_is_said_so_in_the_zip()
    {
        var org = await OrgAsync();
        await f.SeedFileAsync(org.First, $"room:{org.Room}", SeedFile.Text("alpha", "a1.txt"));
        f.Sandbox.Down = true;

        var asked = await ZipOfAsync(org.Amanda, $"/api/rooms/{org.Room}/download");

        asked.Keys.Order(StringComparer.Ordinal).ShouldBe(["WORKSPACE-NOT-INCLUDED.txt", "chats/01 First chat/a1.txt"]);
        Text(asked["WORKSPACE-NOT-INCLUDED.txt"]).ShouldBe("The workspace couldn't be reached.");
    }

    [Fact]
    public async Task only_members_download_or_count()
    {
        var org = await OrgAsync();
        var urls = new[]
        {
            $"/api/rooms/{org.Room}/loss",
            $"/api/rooms/{org.Room}/download",
            $"/api/threads/{org.First}/loss",
            $"/api/threads/{org.First}/download",
        };

        foreach (var url in urls) (await StatusAsync(org.Amanda, url)).ShouldBe(200, $"control: a member, {url}");
        // An admin of the org who is in no room manages it without reading it.
        foreach (var url in urls) (await StatusAsync(org.Outsider, url)).ShouldBe(404, url);
        foreach (var url in new[] { $"/api/rooms/{Guid.NewGuid()}/loss", $"/api/rooms/{Guid.NewGuid()}/download", $"/api/threads/{Guid.NewGuid()}/loss", $"/api/threads/{Guid.NewGuid()}/download" })
            (await StatusAsync(org.Amanda, url)).ShouldBe(404, url);
    }

    [Fact]
    public async Task a_chats_download_holds_its_files_and_the_workspace_only_when_asked()
    {
        var fam = await f.FamilyAsync();
        var privateKey = WorkspaceKey.ForPerson(fam.Jeff, "jules");
        f.Sandbox.Zips[privateKey] = WorkspaceZip;
        f.Sandbox.Zips[WorkspaceKey.ForRoom(fam.G)] = WorkspaceZip;
        await f.SeedFileAsync(fam.PJThread, $"room:{fam.PJ}", SeedFile.Text("private", "mine.txt"));
        await f.SeedFileAsync(fam.GThread, $"room:{fam.G}", SeedFile.Text("shared", "ours.txt"));

        var plain = await ZipOfAsync(fam.Jeff, $"/api/threads/{fam.PJThread}/download");
        plain.Keys.ShouldBe(["chats/01 Chat/mine.txt"]);
        f.Sandbox.ZipsAsked.ShouldBeEmpty();

        var asked = await ZipOfAsync(fam.Jeff, $"/api/threads/{fam.PJThread}/download?workspace=true");
        asked.Keys.Order(StringComparer.Ordinal).ShouldBe(["chats/01 Chat/mine.txt", "workspace.zip"]);
        asked["workspace.zip"].ShouldBe(WorkspaceZip);
        f.Sandbox.ZipsAsked.ShouldBe([privateKey]);

        // A chat of a shared room never clears the room's workspace, so it is neither counted nor held for it.
        var shared = await ZipOfAsync(fam.Jeff, $"/api/threads/{fam.GThread}/download?workspace=true");
        shared.Keys.ShouldBe(["chats/01 Chat/ours.txt"]);
        f.Sandbox.ZipsAsked.ShouldBe([privateKey]);

        var disposition = (await GetAsync(fam.Jeff, $"/api/threads/{fam.PJThread}/download")).Disposition;
        disposition.ShouldStartWith("attachment");
        disposition.ShouldContain("chat.zip");
    }

    [Fact]
    public async Task a_chats_counts_include_the_workspace_only_when_asked_and_only_in_a_private_room()
    {
        var fam = await f.FamilyAsync();
        f.Sandbox.Usage[WorkspaceKey.ForPerson(fam.Jeff, "jules")] = new WorkspaceUsage(3, 300, false);
        f.Sandbox.Usage[WorkspaceKey.ForRoom(fam.G)] = new WorkspaceUsage(9, 900, false);
        await f.SeedFileAsync(fam.PJThread, $"room:{fam.PJ}", SeedFile.Text("private", "mine.txt"));

        (await LossAsync(fam.Jeff, $"/api/threads/{fam.PJThread}/loss")).ShouldBe(new Loss(1, 1, 7, "hidden", null, null, 14, false));
        (await LossAsync(fam.Jeff, $"/api/threads/{fam.PJThread}/loss?workspace=true")).ShouldBe(new Loss(1, 1, 7, "known", 3, 300, 14, false));
        (await LossAsync(fam.Jeff, $"/api/threads/{fam.GThread}/loss?workspace=true")).ShouldBe(new Loss(1, 0, 0, "hidden", null, null, 14, false));
    }

    [Theory]
    [InlineData("../../x", "..-..-x")]
    [InlineData("a/b", "a-b")]
    [InlineData("..", "file")]
    [InlineData("...", "file")]
    [InlineData("   ", "file")]
    [InlineData("", "file")]
    public void zip_entry_names_cannot_leave_their_folder(string title, string expected)
    {
        var name = DownloadZip.EntryName("chats/01 Chat", title, new HashSet<string>());

        name.ShouldBe(expected);
        name.ShouldNotContain("/");
        name.ShouldNotContain("\\");
        name.Split('/', '\\').ShouldNotContain("..");
    }

    [Fact]
    public void a_name_is_cut_and_a_repeat_is_numbered_inside_the_cut()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var long300 = new string('x', 300);

        var first = DownloadZip.EntryName("chats/01 Chat", long300, used);
        var second = DownloadZip.EntryName("chats/01 Chat", long300, used);
        var third = DownloadZip.EntryName("chats/01 Chat", long300, used);

        first.Length.ShouldBe(120);
        second.Length.ShouldBeLessThanOrEqualTo(120);
        second.ShouldEndWith(" (2)");
        third.Length.ShouldBeLessThanOrEqualTo(120);
        third.ShouldEndWith(" (3)");
        new[] { first, second, third }.Distinct().Count().ShouldBe(3);

        var report = DownloadZip.EntryName("chats/01 Chat", "report.txt", used);
        DownloadZip.EntryName("chats/01 Chat", "report.txt", used).ShouldBe("report.txt (2)");
        // The same title in another folder, or in another case, is told apart by the folder and by what an unzip would do.
        report.ShouldBe("report.txt");
        DownloadZip.EntryName("chats/02 Other", "report.txt", used).ShouldBe("report.txt");
        DownloadZip.EntryName("chats/01 Chat", "REPORT.TXT", used).ShouldBe("REPORT.TXT (3)");
        DownloadZip.EntryName("chats/01 Chat", "…", used).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task the_counts_carry_the_backup_days()
    {
        var org = await OrgAsync();
        var settings = f.Host.Services.GetRequiredService<BackupSettings>();
        var (days, offBox) = (settings.Days, settings.OffBox);
        try
        {
            settings.Days = 21;
            settings.OffBox = true;

            var room = await LossAsync(org.Amanda, $"/api/rooms/{org.Room}/loss");
            (room.BackupDays, room.OffBoxCopy).ShouldBe((21, true));
            var thread = await LossAsync(org.Amanda, $"/api/threads/{org.First}/loss");
            (thread.BackupDays, thread.OffBoxCopy).ShouldBe((21, true));
        }
        finally
        {
            (settings.Days, settings.OffBox) = (days, offBox);
        }
    }

    [Fact]
    public async Task a_zip_that_breaks_after_workspace_zip_began_is_not_finished_as_a_good_zip()
    {
        var org = await OrgAsync();
        await f.SeedFileAsync(org.First, $"room:{org.Room}", SeedFile.Text("alpha", "a1.txt"));
        f.Sandbox.Zips[org.Key] = WorkspaceZip;

        // Control: the same download, unbroken, is a whole zip.
        (await ZipOfAsync(org.Amanda, $"/api/rooms/{org.Room}/download")).Keys.ShouldContain("workspace.zip");

        f.Sandbox.ZipBreaksAfter = 1000;

        // The response had begun, so it can't change its status: it is aborted, and the client's read of the body fails. It does not end
        // as a short zip with its end-of-archive record written, which would open as a whole one.
        await Should.ThrowAsync<IOException>(() => GetAsync(org.Amanda, $"/api/rooms/{org.Room}/download"));
    }

    /// <summary>The connection's end of an abort: counts how often the response was aborted.</summary>
    private sealed class AbortProbe : Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature
    {
        public int Aborts { get; private set; }
        public CancellationToken RequestAborted { get; set; }
        public void Abort() => Aborts++;
    }

    [Fact]
    public async Task a_download_that_fails_after_it_began_aborts_the_response()
    {
        var org = await OrgAsync();
        f.Sandbox.Zips[org.Key] = WorkspaceZip;
        f.Sandbox.ZipBreaksAfter = 1000;
        var plan = new DownloadZip.Plan([], [], await f.Sandbox.ZipAsync(org.Key, CancellationToken.None), null);
        var probe = new AbortProbe();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>(probe);
        var body = new MemoryStream();
        http.Response.Body = body;

        await new DownloadZip.Result(plan, "room.zip", f.Host.Services.GetRequiredService<Meshstead.Artifacts.IArtifactFileStore>(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).ExecuteAsync(http);

        probe.Aborts.ShouldBe(1);
        body.Length.ShouldBeGreaterThan(0, "the zip had begun when it broke");
        Should.Throw<InvalidDataException>(() => Entries(body.ToArray()));

        // Control: a sandbox that does not break is not aborted.
        f.Sandbox.ZipBreaksAfter = null;
        var whole = new AbortProbe();
        var other = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        other.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>(whole);
        var wholeBody = new MemoryStream();
        other.Response.Body = wholeBody;
        await new DownloadZip.Result(new DownloadZip.Plan([], [], await f.Sandbox.ZipAsync(org.Key, CancellationToken.None), null), "room.zip",
            f.Host.Services.GetRequiredService<Meshstead.Artifacts.IArtifactFileStore>(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).ExecuteAsync(other);
        whole.Aborts.ShouldBe(0);
        Entries(wholeBody.ToArray())["workspace.zip"].ShouldBe(WorkspaceZip);
    }

    /// <summary>A body that gives its bytes and then waits for ever, as a sandbox that has hung does.</summary>
    private sealed class HangingStream(byte[] first) : Stream
    {
        private int _given;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_given < first.Length)
            {
                var n = Math.Min(buffer.Length, first.Length - _given);
                first.AsMemory(_given, n).CopyTo(buffer);
                _given += n;
                return n;
            }
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NoOwner : IDisposable
    {
        public void Dispose() { }
    }

    /// <summary>Waits for <paramref name="work"/> for a while, and fails when it is still running: a bound that is missing fails here, not by hanging.</summary>
    private static async Task<Exception?> FailureOfAsync(Task work)
    {
        if (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(20))) != work) throw new ShouldAssertException("The download was still waiting for the hung sandbox after 20 seconds.");
        try
        {
            await work;
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [Fact]
    public async Task a_hung_sandbox_does_not_hold_the_download_open()
    {
        var files = f.Host.Services.GetRequiredService<Meshstead.Artifacts.IArtifactFileStore>();
        var output = new MemoryStream();
        var hung = new SandboxZip(new HangingStream(WorkspaceZip[..100]), new NoOwner());

        // Past its budget, the wait ends in a timeout, and the zip is left unfinished.
        (await FailureOfAsync(DownloadZip.WriteAsync(new DownloadZip.Plan([], [], hung, null), output, files, TimeProvider.System,
            TimeSpan.FromMilliseconds(300), CancellationToken.None))).ShouldBeOfType<TimeoutException>();
        Should.Throw<InvalidDataException>(() => Entries(output.ToArray()));

        // A request given up on ends it too, as a cancellation and not as a timeout.
        var other = new SandboxZip(new HangingStream(WorkspaceZip[..100]), new NoOwner());
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        (await FailureOfAsync(DownloadZip.WriteAsync(new DownloadZip.Plan([], [], other, null), new MemoryStream(), files, TimeProvider.System,
            TimeSpan.FromMinutes(5), cancel.Token))).ShouldBeAssignableTo<OperationCanceledException>();
    }
}
