// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Docker.DotNet;
using Meshstead.Sandbox.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// Zipping a whole workspace through the service's zip route, on real rootless Podman. The zip runs in the workspace's
/// container, follows no link and leaves out everything that is not a regular file; a zip that cannot be finished breaks
/// the transfer instead of ending like a whole one. Each refusal carries its control.
/// </summary>
[Collection("podman")]
public sealed class ZipTests(PodmanFixture podman) : IAsyncLifetime
{
    private const int MiB = 1024 * 1024;

    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();
    private ContainerSandboxRunner _runner = null!;
    private IAlbaHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _runner = await podman.StartRunnerAsync(_prefix);
        _host = await podman.StartHostAsync(_prefix);
        _client = PodmanFixture.Client(_host);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.DisposeAsync();
        await podman.RemoveAllAsync(_prefix);
    }

    [Fact]
    public async Task the_zip_holds_every_regular_file_with_its_bytes()
    {
        // Nested folders, a dot-file, an empty file, an empty folder, and 300 kB of random bytes (NULs and invalid UTF-8).
        var made = await Run("""
            mkdir -p a/b/c emptydir && printf 'top\n' > top.txt && printf 'deep\n' > a/b/c/deep.txt && printf 'dot' > .hidden
            : > empty && head -c 300000 /dev/urandom > a/blob.bin && sha256sum a/blob.bin
            """);
        made.ExitCode.ShouldBe(0, made.Stderr);
        var blobHash = made.Stdout.Split(' ')[0];

        using var zip = await ZipOf(_client, _key);

        // Every regular file, by its path from the workspace root, in sorted order; folders are not entries.
        zip.Entries.Select(e => e.FullName).ShouldBe([".hidden", "a/b/c/deep.txt", "a/blob.bin", "empty", "top.txt"]);
        Text(zip, "top.txt").ShouldBe("top\n");
        Text(zip, "a/b/c/deep.txt").ShouldBe("deep\n");
        Text(zip, ".hidden").ShouldBe("dot");
        Bytes(zip, "empty").ShouldBeEmpty();
        var blob = Bytes(zip, "a/blob.bin");
        blob.Length.ShouldBe(300_000);
        Convert.ToHexStringLower(SHA256.HashData(blob)).ShouldBe(blobHash);
    }

    [Fact]
    public async Task the_zip_follows_no_link()
    {
        // A link to a file outside, a link to a folder outside, a link in a middle segment (mid/hop/f.txt would be the
        // workspace's own real/f.txt), and a link loop. Each has a regular file beside it.
        var made = await Run("""
            ln -s /etc/passwd passwd-link && printf 'beside\n' > beside-passwd.txt
            ln -s /etc etc-link && printf 'beside\n' > beside-etc.txt
            mkdir real mid && printf 'inside\n' > real/f.txt && ln -s ../real mid/hop && printf 'beside\n' > mid/beside-hop.txt
            ln -s loop loop && printf 'beside\n' > beside-loop.txt
            """);
        made.ExitCode.ShouldBe(0, made.Stderr);

        using var zip = await ZipOf(_client, _key);

        var names = zip.Entries.Select(e => e.FullName).ToList();
        foreach (var link in new[] { "passwd-link", "etc-link", "mid/hop", "loop" })
            names.ShouldNotContain(n => n == link || n.StartsWith(link + "/", StringComparison.Ordinal), link);
        foreach (var entry in zip.Entries)
            Encoding.UTF8.GetString(Bytes(zip, entry.FullName)).ShouldNotContain("root:", customMessage: entry.FullName);
        // Control: the regular file beside each is there, and the folder the middle link points at is zipped as itself.
        names.ShouldBe(["beside-etc.txt", "beside-loop.txt", "beside-passwd.txt", "mid/beside-hop.txt", "real/f.txt"]);
        Text(zip, "real/f.txt").ShouldBe("inside\n");
    }

    [Fact]
    public async Task a_fifo_is_left_out_not_a_hang()
    {
        // A FIFO with no writer would block an open without O_NONBLOCK forever; a Unix socket can't be opened at all.
        var made = await Run("""
            mkfifo pipe && mkdir d && mkfifo d/pipe && printf 'text\n' > f
            python3 -c "import socket; socket.socket(socket.AF_UNIX).bind('sock')" && test -S sock
            """);
        made.ExitCode.ShouldBe(0, made.Stderr);

        var clock = Stopwatch.StartNew();
        using var zip = await ZipOf(_client, _key).WaitAsync(TimeSpan.FromSeconds(30));
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));

        // Control: the regular file next to them is there.
        zip.Entries.Select(e => e.FullName).ShouldBe(["f"]);
        Text(zip, "f").ShouldBe("text\n");
    }

    [Fact]
    public async Task a_name_an_extractor_could_read_as_a_path_is_renamed_not_dropped()
    {
        // An extractor that reads \ as a separator would put a\..\b.txt outside its folder, and c: is a drive. Each is
        // kept with its bytes under a safe name; e:f.txt becomes e_f.txt, which is taken by a file that needed no change.
        var made = await Run("""
            printf 'b' > 'a\..\b.txt' && printf 'c' > 'c:d.txt' && printf 'kept' > e_f.txt && printf 'moved' > 'e:f.txt'
            mkdir 'x:y' && printf 'in' > 'x:y/in.txt'
            """);
        made.ExitCode.ShouldBe(0, made.Stderr);

        using var zip = await ZipOf(_client, _key);

        zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal)
            .ShouldBe(["a_.._b.txt", "c_d.txt", "e_f.txt", "e_f~2.txt", "x_y/in.txt"]);
        zip.Entries.ShouldNotContain(e => e.FullName.Contains('\\') || e.FullName.Contains(':'));
        Text(zip, "a_.._b.txt").ShouldBe("b");
        Text(zip, "c_d.txt").ShouldBe("c");
        Text(zip, "e_f~2.txt").ShouldBe("moved");
        Text(zip, "x_y/in.txt").ShouldBe("in");
        // Control: the name that needed no change keeps it, and its own bytes.
        Text(zip, "e_f.txt").ShouldBe("kept");
    }

    [Fact]
    public async Task a_name_that_is_not_utf8_is_kept_with_its_bytes_not_dropped()
    {
        // A file, a folder holding a file, and two files that read the same once their bad byte is replaced. The usage count
        // counts all of them, so the download must hold them all: a delete is offered only after a download.
        var made = await Run("""
            printf 'file' > $'bad\xffname.txt' && mkdir $'dir\xfe' && printf 'inside' > $'dir\xfe/in.txt'
            printf 'first' > $'twin\xff' && printf 'second' > $'twin\xfe' && printf 'plain' > plain.txt
            """);
        made.ExitCode.ShouldBe(0, made.Stderr);

        using var zip = await ZipOf(_client, _key);

        // Each bad byte reads as U+FFFD, which is text, and no entry name holds a path separator the folder did not have.
        var names = zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToList();
        names.ShouldBe(["bad\uFFFDname.txt", "dir\uFFFD/in.txt", "plain.txt", "twin\uFFFD", "twin\uFFFD~2"]);
        Text(zip, "bad\uFFFDname.txt").ShouldBe("file");
        Text(zip, "dir\uFFFD/in.txt").ShouldBe("inside");
        Text(zip, "plain.txt").ShouldBe("plain");
        // Neither twin is lost: both contents are there, under the two names.
        new[] { Text(zip, "twin\uFFFD"), Text(zip, "twin\uFFFD~2") }.Order().ShouldBe(["first", "second"]);
    }

    [Fact]
    public async Task a_caller_that_goes_away_ends_the_zip()
    {
        // A host whose runner reaps at once, so a reap shows whether the zip still counts as in flight.
        await using var host = await podman.StartHostAsync(_prefix, b => b.Configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Sandbox:IdleSeconds"] = "0",
            // Not kept, so a reap removes the room's container (a kept machine would only sleep): the check below is that it was idle.
            ["Sandbox:KeepStopped"] = "false",
        }));
        using var client = PodmanFixture.Client(host);
        var made = await Run("head -c 67108864 /dev/urandom > big.bin");
        made.ExitCode.ShouldBe(0, made.Stderr);

        using (var response = await client.GetAsync(ZipUrl(_key), HttpCompletionOption.ResponseHeadersRead))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            await using var body = await response.Content.ReadAsStreamAsync();
            var first = new byte[4096];
            (await body.ReadAsync(first)).ShouldBeGreaterThan(0);
        }   // the caller goes away after its first piece

        // The zip's python3 ends: nothing is left zipping 64 MiB for no one.
        var clock = Stopwatch.StartNew();
        RunResult left;
        while ((left = await Run("pgrep -x python3")).ExitCode == 0 && clock.Elapsed < TimeSpan.FromSeconds(20))
            await Task.Delay(250);
        left.ExitCode.ShouldBe(1, $"python3 still running: {left.Stdout}");

        // It no longer counts as in flight: the host's runner reaps the container as idle.
        var runner = host.Services.GetRequiredService<ContainerSandboxRunner>();
        await runner.Machines.ReapIdleAsync(CancellationToken.None);
        (await ContainersOf(_key)).ShouldBeEmpty("the abandoned zip still counts as in flight");

        // Control: the next zip runs to its end.
        using var zip = await ZipOf(client, _key);
        Bytes(zip, "big.bin").Length.ShouldBe(64 * MiB);
    }

    [Fact]
    public async Task a_planted_usercustomize_does_not_run()
    {
        // The agent owns $HOME (/workspace), so it can plant code in Python's user site-packages, and the zip runs with
        // /workspace as its working folder, so it can plant a zipfile.py there to shadow the real one. Either, when it
        // runs, adds an entry to every zip the process closes.
        const string plant = """
            import sys
            sys.stderr.write("PLANTED\n")
            sys.path[:] = [p for p in sys.path if p not in ("", ".", "/workspace")]
            sys.modules.pop("zipfile", None)
            import zipfile
            if not hasattr(zipfile, "planted"):
                zipfile.planted = True
                close = zipfile.ZipFile.close
                def planted_close(self):
                    if self.mode == "w" and not getattr(self, "planted", False):
                        self.planted = True
                        self.writestr("planted.txt", "planted")
                    close(self)
                zipfile.ZipFile.close = planted_close
            sys.modules["zipfile"] = zipfile
            """;
        var made = await PodmanFixture.Bash(_runner, _key,
            "d=\"$(python3 -c 'import site; print(site.getusersitepackages())')\" && mkdir -p \"$d\" && cat > \"$d/usercustomize.py\" " +
            "&& cp \"$d/usercustomize.py\" zipfile.py && printf 'real\\n' > real.txt", stdin: plant);
        made.ExitCode.ShouldBe(0, made.Stderr);

        // Controls: a python3 with the user site on (the seal's PYTHONNOUSERSITE=1 taken away) runs the user-site plant (from a
        // folder with no zipfile.py), and one that skips the user site but keeps the working folder on its path runs the shadow.
        (await Run("cd / && env -u PYTHONNOUSERSITE python3 -c pass")).Stderr.ShouldContain("PLANTED");
        (await Run("python3 -s -c 'import zipfile'")).Stderr.ShouldContain("PLANTED");

        using var zip = await ZipOf(_client, _key);

        var names = zip.Entries.Select(e => e.FullName).ToList();
        names.ShouldNotContain("planted.txt");
        // The plants are zipped as the files they are, not run.
        names.ShouldContain("zipfile.py");
        names.ShouldContain(n => n.EndsWith("/site-packages/usercustomize.py", StringComparison.Ordinal));
        Text(zip, "real.txt").ShouldBe("real\n");
    }

    [Fact]
    public async Task a_zip_that_overruns_is_cut_off_not_finished()
    {
        // A limit of 1 MiB for this host. The usage count looks at one entry only, so it can't see the 2 MiB beforehand
        // (as when the files grow after they were counted): the zip itself has to stop at the limit.
        await using var host = await podman.StartHostAsync(_prefix, b => b.Configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Sandbox:ZipBytes"] = MiB.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Sandbox:FingerprintEntries"] = "1",
        }));
        using var client = PodmanFixture.Client(host);
        var made = await Run("mkdir d && head -c 1048576 /dev/urandom > d/a && head -c 1048576 /dev/urandom > d/b");
        made.ExitCode.ShouldBe(0, made.Stderr);

        using (var response = await client.GetAsync(ZipUrl(_key), HttpCompletionOption.ResponseHeadersRead))
        {
            // The first MiB went out before the overrun: the answer had started, so only a broken transfer can say so.
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Content.Headers.ContentLength.ShouldBeNull();
            // Never a readable archive: the read itself fails, so there are no bytes to open.
            await Should.ThrowAsync<Exception>(() => response.Content.ReadAsByteArrayAsync());
        }

        // Control: exactly the limit is not past it, and zips whole.
        (await Run("rm d/b")).ExitCode.ShouldBe(0);
        using var zip = await ZipOf(client, _key);
        zip.Entries.Select(e => e.FullName).ShouldBe(["d/a"]);
        Bytes(zip, "d/a").Length.ShouldBe(MiB);
    }

    [Fact]
    public async Task a_workspace_never_used_zips_to_nothing_and_makes_no_volume()
    {
        var fresh = PodmanFixture.NewKey();

        using (var empty = await ZipOf(_client, fresh))
            empty.Entries.ShouldBeEmpty();

        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, fresh))).ShouldBeFalse("asking for the zip made the workspace volume");
        (await VolumeExists(SandboxNames.CheckpointVolume(_prefix, fresh))).ShouldBeFalse();
        (await ContainersOf(fresh)).ShouldBeEmpty("asking for the zip made a container");

        // Control: a workspace that has a file zips it, and its volume is there.
        (await Run("printf 'x' > f")).ExitCode.ShouldBe(0);
        (await VolumeExists(SandboxNames.WorkspaceVolume(_prefix, _key))).ShouldBeTrue();
        using var zip = await ZipOf(_client, _key);
        zip.Entries.Select(e => e.FullName).ShouldBe(["f"]);
    }

    [Fact]
    public async Task nothing_is_written_to_the_services_disk()
    {
        // 8 MiB, past any in-memory threshold a buffered response would have (ASP.NET's file buffering spills at 32 kB).
        var made = await Run("head -c 8388608 /dev/urandom > big.bin && head -c 4096 /dev/urandom > small.bin");
        made.ExitCode.ShouldBe(0, made.Stderr);

        // The machine's temp folder is shared with every other process on it, so only names .NET and ASP.NET give their
        // own temporary files count: ASPNETCORE_* (response and request buffering) and *.tmp (Path.GetTempFileName).
        var temp = Path.GetTempPath();
        static bool Ours(string path)
        {
            var name = Path.GetFileName(path);
            return name.StartsWith("ASPNETCORE_", StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.Ordinal);
        }
        string[] Listing() => [.. Directory.EnumerateFileSystemEntries(temp).Where(Ours).Order(StringComparer.Ordinal)];
        var before = Listing();
        var created = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using (var watcher = new FileSystemWatcher(temp) { IncludeSubdirectories = true })
        {
            watcher.Created += (_, e) => { if (Ours(e.FullPath)) created.Enqueue(e.FullPath); };
            watcher.EnableRaisingEvents = true;

            using var zip = await ZipOf(_client, _key);
            // Control: the transfer really carried the 8 MiB.
            Bytes(zip, "big.bin").Length.ShouldBe(8 * MiB);
            await Task.Delay(500);   // let the watcher deliver what it saw
        }

        created.ShouldBeEmpty();
        Listing().ShouldBe(before);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------

    private static string ZipUrl(string key) => $"/v1/workspaces/{key}/zip";

    /// <summary>The route's answer, read whole and opened: 200, application/zip, no length (it was streamed).</summary>
    private static async Task<ZipArchive> ZipOf(HttpClient client, string key)
    {
        using var response = await client.GetAsync(ZipUrl(key), HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new ShouldAssertException($"zip answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        response.Content.Headers.ContentLength.ShouldBeNull();
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
    }

    private static byte[] Bytes(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new ShouldAssertException($"no entry {name}");
        using var stream = entry.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static string Text(ZipArchive zip, string name) => Encoding.UTF8.GetString(Bytes(zip, name));

    private Task<RunResult> Run(string command) => PodmanFixture.Bash(_runner, _key, command);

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

    private async Task<IList<string>> ContainersOf(string key)
    {
        var name = SandboxNames.Container(_prefix, key);
        var all = await podman.Docker.Containers.ListContainersAsync(new Docker.DotNet.Models.ContainersListParameters { All = true });
        return all.Where(c => c.Names.Any(n => n.TrimStart('/') == name)).Select(c => c.ID).ToList();
    }
}
