using System.Net;
using System.Net.Http.Json;
using Meshstead.Sandbox;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.TestSupport.SandboxContract;

/// <summary>
/// The workspace manifest (<see cref="WorkspaceManifest"/>) as the core sees it, on either backend: the route answers the same
/// parsed tree for the same files, pruned folders are one untracked entry each and are never descended, a link is listed with its
/// target and never followed, and past the entry cap or the output cap the answer says "too many" - never a partial tree. A
/// folder the script cannot read or a walk out of time fails closed (the fixed 500), on each backend alike.
/// </summary>
public abstract class ManifestContract : IAsyncLifetime
{
    private ContractFixture _sandbox = null!;
    private ContractFixture? _outOfTime;

    protected abstract Task<ContractFixture> StartAsync();

    /// <summary>A fixture whose manifest is given a 1 ms bound (the out-of-time row): below any machine's time to launch the walk,
    /// so the run is out of time deterministically rather than by machine speed.</summary>
    protected abstract Task<ContractFixture> StartOutOfTimeAsync();

    protected ContractFixture Sandbox => _sandbox;

    public async ValueTask InitializeAsync() => _sandbox = await StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _sandbox.DisposeAsync();
        if (_outOfTime is not null) await _outOfTime.DisposeAsync();
    }

    private async Task<WorkspaceManifest> ManifestAsync(string key)
    {
        using var response = await Sandbox.Client.GetAsync($"/v1/workspaces/{key}/manifest");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<WorkspaceManifest>())!;
    }

    private const string Tree =
        "mkdir -p src/deep/er && echo one > a.txt && echo two > src/b.txt && echo three > src/deep/er/c.txt "
        + "&& ln -s a.txt link && ln -s src linkdir && mkdir empty && mkfifo pipe";

    [Fact]
    public async Task the_manifest_lists_the_workspace_the_same_on_either_backend()
    {
        var key = ContractFixture.NewKey("person");
        await Sandbox.RunAsync(key, Tree);

        var manifest = await ManifestAsync(key);
        ManifestEntry At(string path) => manifest.Entries.Single(e => e.Path == path);

        manifest.TooMany.ShouldBeFalse();
        // Sorted by path (ordinal); a file carries its size, a folder and a link carry none; a link carries its target.
        manifest.Entries.ShouldBe([
            new ManifestEntry("file", 4, At("a.txt").MtimeNs, At("a.txt").CtimeNs, At("a.txt").Mode, "a.txt", null),
            new ManifestEntry("dir", null, At("empty").MtimeNs, At("empty").CtimeNs, At("empty").Mode, "empty", null),
            new ManifestEntry("link", null, At("link").MtimeNs, At("link").CtimeNs, 511, "link", "a.txt"),
            new ManifestEntry("link", null, At("linkdir").MtimeNs, At("linkdir").CtimeNs, 511, "linkdir", "src"),
            new ManifestEntry("other", 0, At("pipe").MtimeNs, At("pipe").CtimeNs, At("pipe").Mode, "pipe", null),
            new ManifestEntry("dir", null, At("src").MtimeNs, At("src").CtimeNs, At("src").Mode, "src", null),
            new ManifestEntry("file", 4, At("src/b.txt").MtimeNs, At("src/b.txt").CtimeNs, At("src/b.txt").Mode, "src/b.txt", null),
            new ManifestEntry("dir", null, At("src/deep").MtimeNs, At("src/deep").CtimeNs, At("src/deep").Mode, "src/deep", null),
            new ManifestEntry("dir", null, At("src/deep/er").MtimeNs, At("src/deep/er").CtimeNs, At("src/deep/er").Mode, "src/deep/er", null),
            new ManifestEntry("file", 6, At("src/deep/er/c.txt").MtimeNs, At("src/deep/er/c.txt").CtimeNs, At("src/deep/er/c.txt").Mode, "src/deep/er/c.txt", null),
        ]);
        // Metadata is really there: every entry's times are set, and a file's mode carries no execute bit.
        manifest.Entries.ShouldAllBe(e => e.MtimeNs > 0 && e.CtimeNs > 0 && e.Mode > 0);
        manifest.Entries.Where(e => e.Type == "file").ShouldAllBe(e => (e.Mode & 73) == 0);
        // Nothing is listed through a link.
        manifest.Entries.ShouldAllBe(e => !e.Path.StartsWith("linkdir/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task pruned_folders_are_one_untracked_entry_each_and_are_never_descended()
    {
        var key = ContractFixture.NewKey("person");
        await Sandbox.RunAsync(key,
            "for d in node_modules .git .venv __pycache__ .cache .npm .nuget; do mkdir -p $d/deep && echo x > $d/deep/x.txt; done && echo y > keep.txt");

        var manifest = await ManifestAsync(key);

        manifest.Entries.Where(e => e.Type == "untracked").Select(e => e.Path).ShouldBe(
            [".cache", ".git", ".npm", ".nuget", ".venv", "__pycache__", "node_modules"]);
        manifest.Entries.ShouldAllBe(e => !e.Path.Contains("/deep", StringComparison.Ordinal));
        manifest.Entries.ShouldContain(e => e.Type == "file" && e.Path == "keep.txt");
    }

    [Fact]
    public async Task more_entries_than_the_cap_is_no_usable_manifest()
    {
        var over = ContractFixture.NewKey("person");
        await Sandbox.RunAsync(over, "mkdir m && touch m/f{000001..010001}");   // 10,002 entries with m/ itself
        var manifest = await ManifestAsync(over);
        manifest.TooMany.ShouldBeTrue();
        manifest.Entries.ShouldBeEmpty();

        // Control: exactly the cap is a complete manifest.
        var at = ContractFixture.NewKey("person");
        await Sandbox.RunAsync(at, "touch g{000001..010000}");   // 10,000 entries
        var whole = await ManifestAsync(at);
        whole.TooMany.ShouldBeFalse();
        whole.Entries.Count.ShouldBe(SandboxLimits.MaxManifestEntries);
    }

    [Fact]
    public async Task more_output_than_the_cap_is_no_usable_manifest()
    {
        var key = ContractFixture.NewKey("person");
        // 4,500 folders of 255-character names: ~1.2 MB of records, over the 1 MB output cap under the entry cap.
        await Sandbox.RunAsync(key, "python3 -c \"import os; [os.mkdir('x'*250+format(i,'05d')) for i in range(4500)]\"");

        var manifest = await ManifestAsync(key);

        manifest.TooMany.ShouldBeTrue();
        manifest.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_folder_the_script_cannot_read_fails_closed()
    {
        var key = ContractFixture.NewKey("person");
        await Sandbox.RunAsync(key, "mkdir locked && echo f > locked/f.txt && echo o > open.txt && chmod 000 locked");

        using var refused = await Sandbox.Client.GetAsync($"/v1/workspaces/{key}/manifest");
        refused.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        var body = await refused.Content.ReadAsStringAsync();
        body.ShouldContain(SandboxApi.OperationFailed);
        // Fail closed, not skip-on-error: no partial tree is presented.
        body.ShouldNotContain("open.txt");
        body.ShouldNotContain("locked");

        // Control: readable again, the manifest is whole.
        await Sandbox.RunAsync(key, "chmod 755 locked");
        var manifest = await ManifestAsync(key);
        manifest.TooMany.ShouldBeFalse();
        manifest.Entries.ShouldContain(e => e.Type == "file" && e.Path == "locked/f.txt");
        manifest.Entries.ShouldContain(e => e.Type == "file" && e.Path == "open.txt");
    }

    [Fact]
    public async Task out_of_time_fails_closed()
    {
        _outOfTime ??= await StartOutOfTimeAsync();
        var key = ContractFixture.NewKey("person");
        // 40,000 entries; the 1 ms bound is below any machine's time to launch the walk at all, so the run is
        // out of time deterministically - no machine-speed premise.
        await _outOfTime.RunAsync(key, "mkdir many && cd many && for d in $(seq 1 80); do mkdir $d && (cd $d && touch $(seq 1 500)); done");
        await _outOfTime.RunAsync(key, "true");

        using var refused = await _outOfTime.Client.GetAsync($"/v1/workspaces/{key}/manifest");
        refused.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await refused.Content.ReadAsStringAsync()).ShouldContain(SandboxApi.TookTooLong);
        // The budget refuses the run before the walk starts: no walk is left running.
        (await _outOfTime.GoneWithinAsync(key, "impor[t] os", TimeSpan.FromSeconds(15))).ShouldBe(0);

        // Control: given the usual bound, the same-size workspace answers (over the entry cap, so "too many" - a complete answer, fast).
        var calm = ContractFixture.NewKey("person");
        await Sandbox.RunAsync(calm, "mkdir many && cd many && for d in $(seq 1 80); do mkdir $d && (cd $d && touch $(seq 1 500)); done");
        (await ManifestAsync(calm)).TooMany.ShouldBeTrue();
    }
}
