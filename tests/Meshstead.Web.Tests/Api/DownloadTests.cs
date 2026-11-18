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
    /// An org: an admin who owns the room, a member, a member who is on the tag rule and is shared files, a guest, and an admin who is in no room. A shared room
    /// with all four in it, and two chats.
    /// </summary>
    private sealed record Org(Guid Id, Guid Admin, Guid Member, Guid OnRule, Guid Guest, Guid Outsider, Guid Room, Guid First, Guid Second)
    {
        public string Key => WorkspaceKey.ForRoom(Room);
    }

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var onRule = (await f.AddPersonAsync(admin, "On rule")).PersonId;
        var guest = (await f.AddPersonAsync(admin, "Guest", OrgRole.Guest)).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider admin", OrgRole.Admin)).PersonId;
        await f.CreateAgentAsync(admin);
        var room = await f.CreateSharedRoomAsync(admin, "Room", [admin, member, onRule, guest], ["jules"]);
        var first = await f.StartThreadAsync(admin, room, "First chat");
        var second = await f.StartThreadAsync(admin, room, "Second chat");
        return new Org(await f.OrgOfAsync(admin), admin, member, onRule, guest, outsider, room, first, second);
    }

    /// <summary>
    /// A third chat of the room with a file in it, closed as a delete closes it: it is gone to everyone, and neither the counts nor the zip
    /// may hold the file (the file store alone would still list it).
    /// </summary>
    private async Task ClosedChatWithFileAsync(Org org)
    {
        var closed = await f.StartThreadAsync(org.Admin, org.Room, "Closing chat");
        await f.SeedFileAsync(closed, $"room:{org.Room}", SeedFile.Text("from the closed chat, a file nobody may see", "closed-chat-file.txt"));
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(closed, new ThreadClosed(org.Admin, DateTimeOffset.UtcNow));
        await session.SaveChangesAsync();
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
        await ClosedChatWithFileAsync(org);

        var (status, contentType, disposition, body) = await GetAsync(org.Member, $"/api/rooms/{org.Room}/download");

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
        await TagRuleAsync(org.Admin, org.OnRule);
        await f.SeedFileAsync(org.First, scope, SeedFile.Text("for everybody", "everyone.txt"));
        await f.SeedFileAsync(org.First, $"person:{org.OnRule}", SeedFile.Text($"SHARED-ONLY-{marker}", $"shared-only-{marker}.txt"));
        await f.SeedFileAsync(org.Second, scope, SeedFile.Text($"WORK-{marker}", $"work-{marker}.txt"), tags: ["work"]);
        await f.SeedListAsync(org.Id, scope, "Open list", org.Admin, "anyone may read this");
        var quiet = await f.SeedListAsync(org.Id, scope, $"Quiet {marker}", org.Admin, $"QUIET-{marker}");
        await WriteWithoutGuestAsync(quiet.Id);

        // The guest is on neither the person-scoped file nor the tag rule, and the quiet list was written with no guest listening.
        var asGuest = await GetAsync(org.Guest, $"/api/rooms/{org.Room}/download");
        asGuest.Status.ShouldBe(200);
        var seen = Entries(asGuest.Body);
        seen.Keys.Order(StringComparer.Ordinal).ShouldBe(["chats/01 First chat/everyone.txt", "lists/Open list.md"]);
        var everything = string.Concat(seen.Keys) + string.Concat(seen.Values.Select(Text)) + Latin1(asGuest.Body);
        everything.ShouldNotContain(marker);

        // A plain member is on neither the person-scoped file nor the tag rule, but the quiet list is theirs.
        var asMember = Entries((await GetAsync(org.Member, $"/api/rooms/{org.Room}/download")).Body);
        asMember.Keys.ShouldContain($"lists/Quiet {marker}.md");
        asMember.Keys.ShouldNotContain(k => k.Contains("shared-only") || k.Contains("work-"));

        // Control: the member whom the file was shared with and who is on the rule, gets all of them.
        var asOnRule = Entries((await GetAsync(org.OnRule, $"/api/rooms/{org.Room}/download")).Body);
        asOnRule.Keys.Order(StringComparer.Ordinal).ShouldBe(
        [
            "chats/01 First chat/everyone.txt",
            "chats/01 First chat/shared-only-" + marker + ".txt",
            "chats/02 Second chat/work-" + marker + ".txt",
            "lists/Open list.md",
            "lists/Quiet " + marker + ".md",
            "workspace.zip",
        ]);
        Text(asOnRule[$"chats/01 First chat/shared-only-{marker}.txt"]).ShouldBe($"SHARED-ONLY-{marker}");
        Text(asOnRule[$"chats/02 Second chat/work-{marker}.txt"]).ShouldBe($"WORK-{marker}");
    }

    private static string Latin1(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    [Fact]
    public async Task a_requester_who_may_not_read_the_workspace_gets_no_workspace_zip()
    {
        var org = await OrgAsync();
        await TagRuleAsync(org.Admin, org.OnRule);
        await TaintAsync(org.Key);
        f.Sandbox.Zips[org.Key] = WorkspaceZip;

        foreach (var person in new[] { org.Member, org.Guest })
        {
            var entries = await ZipOfAsync(person, $"/api/rooms/{org.Room}/download");
            entries.Keys.ShouldNotContain("workspace.zip");
            entries.Keys.ShouldNotContain("WORKSPACE-NOT-INCLUDED.txt", "a workspace the requester may not read is not mentioned at all");
        }
        f.Sandbox.ZipsAsked.ShouldBeEmpty("a workspace nobody asked may read is not asked for");

        // Control: a member on the rule gets it.
        var onRule = await ZipOfAsync(org.OnRule, $"/api/rooms/{org.Room}/download");
        onRule["workspace.zip"].ShouldBe(WorkspaceZip);
        f.Sandbox.ZipsAsked.ShouldBe([org.Key]);
    }

    [Fact]
    public async Task counts_cover_only_what_the_requester_may_see()
    {
        var org = await OrgAsync();
        var scope = $"room:{org.Room}";
        await TagRuleAsync(org.Admin, org.OnRule);
        await TaintAsync(org.Key);
        await f.SeedFileAsync(org.First, scope, SeedFile.Text("12345", "everyone.txt"));
        await f.SeedFileAsync(org.First, $"person:{org.OnRule}", SeedFile.Text("1234567", "shared-only.txt"));
        await f.SeedFileAsync(org.Second, scope, SeedFile.Text("123456789", "work.txt"), tags: ["work"]);
        f.Sandbox.Usage[org.Key] = new WorkspaceUsage(214, 38_000_000, false);
        await ClosedChatWithFileAsync(org);

        var onRule = await LossAsync(org.OnRule, $"/api/rooms/{org.Room}/loss");
        onRule.ShouldBe(new Loss(2, 3, 21, "known", 214, 38_000_000, 14, false));

        var member = await LossAsync(org.Member, $"/api/rooms/{org.Room}/loss");
        member.ShouldBe(new Loss(2, 1, 5, "hidden", null, null, 14, false));
        var guest = await LossAsync(org.Guest, $"/api/rooms/{org.Room}/loss");
        guest.ShouldBe(member);
        f.Sandbox.UsageAsked.ShouldBe([org.Key], "only the on-rule member's count asked the sandbox: a workspace that is hidden is not measured");
    }

    [Fact]
    public async Task counts_say_unknown_when_the_sandbox_cannot_answer()
    {
        var org = await OrgAsync();
        var url = $"/api/rooms/{org.Room}/loss";
        f.Sandbox.Usage[org.Key] = new WorkspaceUsage(7, 700, false);

        // Control: a sandbox that answers.
        (await LossAsync(org.Member, url)).ShouldBe(new Loss(2, 0, 0, "known", 7, 700, 14, false));

        f.Sandbox.Down = true;
        (await LossAsync(org.Member, url)).ShouldBe(new Loss(2, 0, 0, "unknown", null, null, 14, false));
        f.Sandbox.Down = false;

        f.Sandbox.Protocol = 1; // a sandbox from before the usage route
        (await LossAsync(org.Member, url)).ShouldBe(new Loss(2, 0, 0, "unknown", null, null, 14, false));
        f.Sandbox.Protocol = SandboxProtocol.Current;

        f.Sandbox.Usage[org.Key] = new WorkspaceUsage(7, 700, true); // the count was cut: a floor, not the whole
        (await LossAsync(org.Member, url)).ShouldBe(new Loss(2, 0, 0, "unknown", null, null, 14, false));
    }

    [Fact]
    public async Task a_workspace_over_two_gib_is_too_large_and_the_shared_files_still_download()
    {
        var org = await OrgAsync();
        await f.SeedFileAsync(org.First, $"room:{org.Room}", SeedFile.Text("alpha", "a1.txt"));
        f.Sandbox.Usage[org.Key] = new WorkspaceUsage(900, 3L * 1_073_741_824, false);

        (await LossAsync(org.Member, $"/api/rooms/{org.Room}/loss")).ShouldBe(new Loss(2, 1, 5, "tooLarge", 900, 3L * 1_073_741_824, 14, false));

        var withoutWorkspace = await ZipOfAsync(org.Member, $"/api/rooms/{org.Room}/download?workspace=false");
        withoutWorkspace.Keys.ShouldBe(["chats/01 First chat/a1.txt"]);
        Text(withoutWorkspace["chats/01 First chat/a1.txt"]).ShouldBe("alpha");

        // Asked for, the zip says why the workspace is not in it, and the files are.
        var asked = await ZipOfAsync(org.Member, $"/api/rooms/{org.Room}/download");
        asked.Keys.Order(StringComparer.Ordinal).ShouldBe(["WORKSPACE-NOT-INCLUDED.txt", "chats/01 First chat/a1.txt"]);
        Text(asked["WORKSPACE-NOT-INCLUDED.txt"]).ShouldBe("The workspace is too large to download here.");
    }

    [Fact]
    public async Task a_workspace_that_cannot_be_reached_is_said_so_in_the_zip()
    {
        var org = await OrgAsync();
        await f.SeedFileAsync(org.First, $"room:{org.Room}", SeedFile.Text("alpha", "a1.txt"));
        f.Sandbox.Down = true;

        var asked = await ZipOfAsync(org.Member, $"/api/rooms/{org.Room}/download");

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

        foreach (var url in urls) (await StatusAsync(org.Member, url)).ShouldBe(200, $"control: a member, {url}");
        // An admin of the org who is in no room manages it without reading it.
        foreach (var url in urls) (await StatusAsync(org.Outsider, url)).ShouldBe(404, url);
        foreach (var url in new[] { $"/api/rooms/{Guid.NewGuid()}/loss", $"/api/rooms/{Guid.NewGuid()}/download", $"/api/threads/{Guid.NewGuid()}/loss", $"/api/threads/{Guid.NewGuid()}/download" })
            (await StatusAsync(org.Member, url)).ShouldBe(404, url);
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
    public void a_zip_entry_keeps_the_files_extension_and_a_repeat_is_numbered_before_it()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string title = "Headlines \u2014 Tuesday 17 November 2026";

        DownloadZip.EntryName("chats/01 Chat", title, used, "html").ShouldBe(title + ".html");
        DownloadZip.EntryName("chats/01 Chat", title, used, "html").ShouldBe(title + " (2).html");
        // A title that already ends in the extension is not doubled, and its repeat is numbered before the extension too.
        DownloadZip.EntryName("chats/01 Chat", "report.CSV", used, "csv").ShouldBe("report.CSV");
        DownloadZip.EntryName("chats/01 Chat", "report.CSV", used, "csv").ShouldBe("report (2).CSV");
        // No extension: as before.
        DownloadZip.EntryName("chats/01 Chat", "plain", used, null).ShouldBe("plain");
        DownloadZip.EntryName("chats/01 Chat", "plain", used, null).ShouldBe("plain (2)");
        // Nothing but dots in the title is still "file", and the extension still follows.
        DownloadZip.EntryName("chats/01 Chat", "...", used, "html").ShouldBe("file.html");
    }

    [Fact]
    public void an_older_file_named_with_the_extension_and_a_newer_one_with_it_kept_do_not_share_a_name()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        DownloadZip.EntryName("chats/01 Chat", "Headlines.html", used, null).ShouldBe("Headlines.html");
        DownloadZip.EntryName("chats/01 Chat", "Headlines", used, "html").ShouldBe("Headlines (2).html");
        DownloadZip.EntryName("chats/01 Chat", "Headlines.HTML", used, "html").ShouldBe("Headlines (3).HTML");
    }

    [Fact]
    public void a_stored_extension_that_is_not_plain_is_left_off_a_zip_entry_and_cannot_make_a_path()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        DownloadZip.EntryName("chats/01 Chat", "Notes", used, "../x").ShouldBe("Notes");
        DownloadZip.EntryName("chats/01 Chat", "More", used, "..").ShouldBe("More");
        var name = DownloadZip.EntryName("chats/01 Chat", "Plans", used, "/etc/passwd");
        name.ShouldBe("Plans");
        name.ShouldNotContain("/");
    }

    [Fact]
    public void a_long_title_is_cut_before_the_extension_not_through_it()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var long300 = new string('x', 300);

        var first = DownloadZip.EntryName("chats/01 Chat", long300, used, "html");
        var second = DownloadZip.EntryName("chats/01 Chat", long300, used, "html");

        first.Length.ShouldBe(120);
        first.ShouldEndWith("x.html");
        second.Length.ShouldBeLessThanOrEqualTo(120);
        second.ShouldEndWith(" (2).html");
        first.ShouldNotBe(second);
    }

    [Fact]
    public async Task the_zip_names_a_shared_file_by_its_title_and_extension_and_an_older_file_by_its_title()
    {
        var org = await OrgAsync();
        var scope = $"room:{org.Room}";
        await f.SeedFileAsync(org.First, scope, SeedFile.Text("<h1>1</h1>", "Headlines") with { FileExtension = "html" });
        await f.SeedFileAsync(org.First, scope, SeedFile.Text("<h1>2</h1>", "Headlines") with { FileExtension = "html" });
        await f.SeedFileAsync(org.First, scope, SeedFile.Text("old", "Older notes"));
        f.Sandbox.Zips[org.Key] = WorkspaceZip;

        var (status, _, _, body) = await GetAsync(org.Member, $"/api/rooms/{org.Room}/download");

        status.ShouldBe(200);
        var entries = Entries(body);
        entries.Keys.Order(StringComparer.Ordinal).ShouldBe(
        [
            "chats/01 First chat/Headlines (2).html",
            "chats/01 First chat/Headlines.html",
            "chats/01 First chat/Older notes",
            "workspace.zip",
        ]);
        Text(entries["chats/01 First chat/Headlines.html"]).ShouldBe("<h1>1</h1>");
        Text(entries["chats/01 First chat/Headlines (2).html"]).ShouldBe("<h1>2</h1>");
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

            var room = await LossAsync(org.Member, $"/api/rooms/{org.Room}/loss");
            (room.BackupDays, room.OffBoxCopy).ShouldBe((21, true));
            var thread = await LossAsync(org.Member, $"/api/threads/{org.First}/loss");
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
        (await ZipOfAsync(org.Member, $"/api/rooms/{org.Room}/download")).Keys.ShouldContain("workspace.zip");

        f.Sandbox.ZipBreaksAfter = 1000;

        // The response had begun, so it can't change its status: it is aborted, and the client's read of the body fails. It does not end
        // as a short zip with its end-of-archive record written, which would open as a whole one.
        await Should.ThrowAsync<IOException>(() => GetAsync(org.Member, $"/api/rooms/{org.Room}/download"));
    }

    /// <summary>The connection's end of an abort: counts how often the response was aborted.</summary>
    private sealed class AbortProbe : Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature
    {
        public int Aborts { get; private set; }
        public CancellationToken RequestAborted { get; set; }
        public void Abort() => Aborts++;
    }

    private static Workspace RoomWorkspace(Org org) => new(org.Key, Scope.Room(new RoomId(org.Room)));

    [Fact]
    public async Task a_download_that_fails_after_it_began_aborts_the_response()
    {
        var org = await OrgAsync();
        f.Sandbox.Zips[org.Key] = WorkspaceZip;
        f.Sandbox.ZipBreaksAfter = 1000;
        var plan = new DownloadZip.Plan([], [], RoomWorkspace(org));
        var probe = new AbortProbe();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>(probe);
        var body = new MemoryStream();
        http.Response.Body = body;

        await new DownloadZip.Result(plan, "room.zip", f.Sandbox, f.Host.Services.GetRequiredService<Meshstead.Artifacts.IArtifactFileStore>(), TimeProvider.System,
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
        await new DownloadZip.Result(new DownloadZip.Plan([], [], RoomWorkspace(org)), "room.zip", f.Sandbox,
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
        var org = await OrgAsync();
        var files = f.Host.Services.GetRequiredService<Meshstead.Artifacts.IArtifactFileStore>();
        var output = new MemoryStream();
        f.Sandbox.Zips[org.Key] = WorkspaceZip;
        f.Sandbox.WrapZip = (_, _) => new HangingStream(WorkspaceZip[..100]);

        // Past its budget, the wait ends in a timeout, and the zip is left unfinished.
        (await FailureOfAsync(DownloadZip.WriteAsync(new DownloadZip.Plan([], [], RoomWorkspace(org)), output, f.Sandbox, files, TimeProvider.System,
            TimeSpan.FromMilliseconds(300), CancellationToken.None))).ShouldBeOfType<TimeoutException>();
        Should.Throw<InvalidDataException>(() => Entries(output.ToArray()));

        // A request given up on ends it too, as a cancellation and not as a timeout.
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        (await FailureOfAsync(DownloadZip.WriteAsync(new DownloadZip.Plan([], [], RoomWorkspace(org)), new MemoryStream(), f.Sandbox, files, TimeProvider.System,
            TimeSpan.FromMinutes(5), cancel.Token))).ShouldBeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task a_download_whose_response_never_runs_holds_no_sandbox_stream()
    {
        var org = await OrgAsync();
        f.Sandbox.Zips[org.Key] = WorkspaceZip;
        await using var scope = f.Host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        // What the gate (LoadAsync) and the caller middleware hand the endpoint: the caller as a Person, and the room it let them into.
        var session = services.GetRequiredService<IQuerySession>();
        var caller = (await session.LoadAsync<Meshstead.Orgs.Person>(org.Member)).ShouldNotBeNull();
        var (problem, room) = await DownloadRoomEndpoint.LoadAsync(org.Room, caller, session, CancellationToken.None);
        problem.ShouldBeSameAs(Wolverine.Http.WolverineContinue.NoProblems, "control: the member is in the room");

        // The endpoint has answered, and the response it returned has not been written (the request ended first, say).
        var result = await DownloadRoomEndpoint.Get(room.ShouldNotBeNull(), caller, session,
            services.GetRequiredService<Meshstead.Artifacts.ChatArtifactStore>(), services.GetRequiredService<IOrgSnapshotSource>(), f.Sandbox,
            services.GetRequiredService<Meshstead.Artifacts.IArtifactFileStore>(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);

        result.ShouldBeOfType<DownloadZip.Result>();
        f.Sandbox.ZipsAsked.ShouldBeEmpty("planning opens nothing of the sandbox, so a response that never runs leaves nothing open");

        // Written, it opens the workspace's zip, and puts it in.
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var body = new MemoryStream();
        http.Response.Body = body;
        await result.ExecuteAsync(http);
        f.Sandbox.ZipsAsked.ShouldBe([org.Key]);
        Entries(body.ToArray())["workspace.zip"].ShouldBe(WorkspaceZip);
    }

    /// <summary>A workspace record the store can't turn back into a <see cref="WorkspaceTaint"/>: its tag list is a string.</summary>
    private async Task UnreadableTaintAsync(string key)
    {
        var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;
        await using var connection = new Npgsql.NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            $"insert into \"{schema}\".mt_doc_workspacetaint (id, data, mt_dotnet_type) values (@id, @data::jsonb, 'Meshstead.Tools.WorkspaceTaint, Meshstead.Tools')", connection);
        command.Parameters.AddWithValue("id", key);
        command.Parameters.AddWithValue("data", $"{{\"Id\":\"{key}\",\"Tags\":\"not a list\",\"WrittenWithoutGuest\":false}}");
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task a_workspace_whose_record_cannot_be_read_is_not_included_and_not_measured()
    {
        var org = await OrgAsync();
        f.Sandbox.Zips[org.Key] = WorkspaceZip;
        f.Sandbox.Usage[org.Key] = new WorkspaceUsage(5, 500, false);

        // Control: with no record the member reads the workspace, in the zip and in the counts.
        (await ZipOfAsync(org.Member, $"/api/rooms/{org.Room}/download")).Keys.ShouldContain("workspace.zip");
        (await LossAsync(org.Member, $"/api/rooms/{org.Room}/loss")).Workspace.ShouldBe("known");
        f.Sandbox.ZipsAsked.Clear();
        f.Sandbox.UsageAsked.Clear();
        f.Logs.Clear();

        await UnreadableTaintAsync(org.Key);

        var entries = await ZipOfAsync(org.Member, $"/api/rooms/{org.Room}/download");
        entries.Keys.ShouldNotContain("workspace.zip");
        entries.Keys.ShouldNotContain("WORKSPACE-NOT-INCLUDED.txt", "a workspace the requester may not read is not mentioned");
        (await LossAsync(org.Member, $"/api/rooms/{org.Room}/loss")).ShouldBe(new Loss(2, 0, 0, "hidden", null, null, 14, false));
        f.Sandbox.ZipsAsked.ShouldBeEmpty();
        f.Sandbox.UsageAsked.ShouldBeEmpty();
        // One warning for the download and one for the count, each holding only the workspace's key and the kind of failure: not the
        // exception's message (which names the JSON path and the type it could not become) and no attached exception.
        var warnings = f.Logs.Entries.Where(e => e.StartsWith("Warning") && e.Contains(org.Key)).ToList();
        warnings.Count.ShouldBe(2, string.Join("\n", warnings));
        foreach (var warning in warnings)
            System.Text.RegularExpressions.Regex.IsMatch(warning,
                $@"^Warning [\w.`]+: The record of workspace {org.Key} could not be read \(\w+\), so it is treated as not readable$").ShouldBeTrue(warning);
        f.Logs.Entries.ShouldNotContain(e => e.Contains("$.Tags") || e.Contains("could not be converted") || e.Contains(" exception: "));

        // Control: the record made readable again is read.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.DeleteWhere<WorkspaceTaint>(t => t.Id == org.Key);
            session.Insert(new WorkspaceTaint { Id = org.Key, Tags = [], WrittenWithoutGuest = false });
            await session.SaveChangesAsync();
        }
        (await ZipOfAsync(org.Member, $"/api/rooms/{org.Room}/download")).Keys.ShouldContain("workspace.zip");
    }
}
