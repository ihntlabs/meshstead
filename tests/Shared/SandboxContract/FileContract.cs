using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.TestSupport.SandboxContract;

/// <summary>
/// A workspace's files through the file routes: a write, a read and a listing; the zip of the whole workspace; an export of one file
/// as bytes; its usage; and its fingerprint, which is the same while nothing changes and differs once something does.
/// </summary>
public abstract class FileContract : IAsyncLifetime
{
    private ContractFixture _sandbox = null!;

    protected abstract Task<ContractFixture> StartAsync();

    protected ContractFixture Sandbox => _sandbox;

    public async ValueTask InitializeAsync() => _sandbox = await StartAsync();
    public async ValueTask DisposeAsync() => await _sandbox.DisposeAsync();

    private HttpClient Client => Sandbox.Client;

    [Fact]
    public async Task a_file_written_is_read_back_and_listed()
    {
        var key = ContractFixture.NewKey("person");
        await Sandbox.WriteAsync(key, "notes/a.txt", "hello\n");
        await Sandbox.WriteAsync(key, "notes/b.txt", "h\u00e9llo\n");

        (await Client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{key}/files?path=notes/a.txt"))
            .ShouldBe(new FileContent("hello\n", 6, false, false));
        (await Client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{key}/files?path=notes/b.txt"))
            .ShouldBe(new FileContent("h\u00e9llo\n", 7, false, false));
        var listing = await Client.GetFromJsonAsync<FileListing>($"/v1/workspaces/{key}/entries?path=notes");
        listing!.Cut.ShouldBeFalse();
        listing.Entries.ShouldBe([new FileEntry("a.txt", "file", 6), new FileEntry("b.txt", "file", 7)]);
        (await Sandbox.RunAsync(key, "cat notes/a.txt")).Stdout.ShouldBe("hello\n");   // the same file a command sees

        using var missing = await Client.GetAsync($"/v1/workspaces/{key}/files?path=notes/none.txt");
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task the_zip_holds_the_workspace_files()
    {
        var key = ContractFixture.NewKey("person");
        (await Sandbox.RunAsync(key, "mkdir -p d && printf 'top\\n' > top.txt && printf 'deep\\n' > d/deep.txt")).ExitCode.ShouldBe(0);

        using var response = await Client.GetAsync($"/v1/workspaces/{key}/zip");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ShouldBe(["d/deep.txt", "top.txt"]);
        using var deep = new StreamReader(zip.GetEntry("d/deep.txt")!.Open());
        (await deep.ReadToEndAsync()).ShouldBe("deep\n");
    }

    [Fact]
    public async Task an_export_is_the_files_bytes()
    {
        var key = ContractFixture.NewKey("person");
        (await Sandbox.RunAsync(key, "mkdir -p outputs && printf 'a\\000b\\377' > outputs/x.bin")).ExitCode.ShouldBe(0);

        using var response = await Client.GetAsync($"/v1/workspaces/{key}/exports?path=outputs/x.bin&max=100");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe(new byte[] { (byte)'a', 0, (byte)'b', 0xff });

        using var tooSmall = await Client.GetAsync($"/v1/workspaces/{key}/exports?path=outputs/x.bin&max=3");   // control: max is held to
        tooSmall.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task usage_counts_the_files_and_their_bytes()
    {
        var key = ContractFixture.NewKey("person");
        (await Client.GetFromJsonAsync<WorkspaceUsage>($"/v1/workspaces/{key}/usage")).ShouldBe(new WorkspaceUsage(0, 0, false));
        (await Sandbox.RunAsync(key, "mkdir d && printf 'aaa' > a && printf 'bbbbb' > d/b")).ExitCode.ShouldBe(0);
        (await Client.GetFromJsonAsync<WorkspaceUsage>($"/v1/workspaces/{key}/usage")).ShouldBe(new WorkspaceUsage(2, 8, false));
    }

    [Fact]
    public async Task the_fingerprint_changes_only_when_the_files_do()
    {
        var key = ContractFixture.NewKey("person");
        (await Sandbox.RunAsync(key, "printf a > f")).ExitCode.ShouldBe(0);
        var first = (await Client.GetFromJsonAsync<WorkspaceFingerprint>($"/v1/workspaces/{key}/fingerprint"))!.Value;
        first.ShouldNotBeNull();
        (await Sandbox.RunAsync(key, "cat f")).ExitCode.ShouldBe(0);
        (await Client.GetFromJsonAsync<WorkspaceFingerprint>($"/v1/workspaces/{key}/fingerprint"))!.Value.ShouldBe(first, "a read changed it");

        (await Sandbox.RunAsync(key, "printf ab > g")).ExitCode.ShouldBe(0);
        (await Client.GetFromJsonAsync<WorkspaceFingerprint>($"/v1/workspaces/{key}/fingerprint"))!.Value.ShouldNotBe(first);
    }
}
