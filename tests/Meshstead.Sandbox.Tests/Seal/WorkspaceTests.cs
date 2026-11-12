using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>A workspace's files, through the runner and through the service's API, on real rootless Podman.</summary>
[Collection("podman")]
public sealed class WorkspaceTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();
    private PodmanSandboxRunner _runner = null!;

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix);
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    [Fact]
    public async Task a_new_workspace_is_writable_by_the_sandbox_user()
    {
        var owner = await Run("stat -c %u:%g /workspace");
        owner.Stdout.ShouldBe("10001:10001\n");
        var write = await Run("echo hi > a.txt && mkdir -p d/e && touch d/e/f && cat a.txt");
        write.ExitCode.ShouldBe(0, write.Stderr);
        write.Stdout.ShouldBe("hi\n");
    }

    [Fact]
    public async Task a_workspace_keeps_its_files_between_runs()
    {
        (await Run("echo kept > kept.txt")).ExitCode.ShouldBe(0);
        (await Run("cat kept.txt")).Stdout.ShouldBe("kept\n");

        // The files live in the volume, not the container: they outlast it.
        var id = await _runner.Containers.EnsureAsync(_key, CancellationToken.None);
        await podman.Docker.Containers.RemoveContainerAsync(id, new Docker.DotNet.Models.ContainerRemoveParameters { Force = true });
        (await Run("cat kept.txt")).Stdout.ShouldBe("kept\n");
        (await _runner.Containers.EnsureAsync(_key, CancellationToken.None)).ShouldNotBe(id);
    }

    [Fact]
    public async Task stdin_reaches_the_command()
    {
        var result = await PodmanFixture.Bash(_runner, _key, "python3 -", stdin: "import sys\nprint('from stdin', 6 * 7)\n");
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("from stdin 42\n");
    }

    [Fact]
    public async Task a_large_stdin_that_the_command_never_reads_does_not_hang()
    {
        var clock = Stopwatch.StartNew();
        var result = await PodmanFixture.Bash(_runner, _key, "echo done", stdin: new string('x', SandboxLimits.MaxStdinBytes));
        result.Stdout.ShouldBe("done\n");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        // Control: a command that reads it gets all of it.
        (await PodmanFixture.Bash(_runner, _key, "wc -c", stdin: new string('x', SandboxLimits.MaxStdinBytes))).Stdout.Trim()
            .ShouldBe(SandboxLimits.MaxStdinBytes.ToString());
    }

    [Fact]
    public async Task a_path_with_shell_metacharacters_is_only_a_file_name()
    {
        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);
        const string name = "$(touch pwned).txt";

        var write = await client.PutAsJsonAsync(Files(name), new WriteFileRequest("hello"));
        write.StatusCode.ShouldBe(HttpStatusCode.OK, await write.Content.ReadAsStringAsync());

        var listing = await client.GetFromJsonAsync<FileListing>($"/v1/workspaces/{_key}/entries?path=.");
        listing!.Entries.Select(e => e.Name).ShouldBe([name]);
        (await Run("ls -A")).Stdout.ShouldBe(name + "\n");
    }

    [Fact]
    public async Task listing_a_path_named_like_an_option_deletes_nothing()
    {
        // A folder really named "-delete": the script's own checks (it exists, it is a folder) pass, so the name reaches
        // find, and only the script's argv keeps it a path there. With no such folder the script stops before find.
        const string three = "touch a b c && mkdir -- -delete";
        (await Run(three)).ExitCode.ShouldBe(0);

        // Bypassing the path rule: the script's own argv still keeps it a path.
        var list = await _runner.RunAsync(new RunSpec(_key, FileArgv.List("-delete"), null, TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, null), CancellationToken.None);
        (await Run("LC_ALL=C ls -A")).Stdout.ShouldBe("-delete\na\nb\nc\n");
        list.ExitCode.ShouldBe(0, list.Stderr);
        list.Stdout.ShouldBeEmpty("the folder is empty");

        // Control: the same words as a bare argv, by hand in another workspace, do delete them.
        var other = PodmanFixture.NewKey();
        (await PodmanFixture.Bash(_runner, other, three)).ExitCode.ShouldBe(0);
        await _runner.RunAsync(new RunSpec(other, ["find", "-delete", "-mindepth", "1", "-maxdepth", "1"], null, TimeSpan.FromSeconds(30), SandboxLimits.MaxOutputBytes, null), CancellationToken.None);
        (await PodmanFixture.Bash(_runner, other, "ls -A")).Stdout.ShouldBeEmpty();
    }

    [Fact]
    public async Task reading_a_fifo_is_refused_not_a_hang()
    {
        (await Run("mkfifo p && mkdir d && echo text > f")).ExitCode.ShouldBe(0);
        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);

        foreach (var path in new[] { "p", "d" })
        {
            var clock = Stopwatch.StartNew();
            var response = await client.GetAsync(Files(path));
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, path);
            (await response.Content.ReadFromJsonAsync<Problem>())!.Title.ShouldBe("That is not a file.");
        }
        // Control: a regular file next to them reads.
        (await client.GetFromJsonAsync<FileContent>(Files("f")))!.Text.ShouldBe("text\n");
    }

    [Fact]
    public async Task a_file_that_cannot_be_read_says_so()
    {
        (await Run("echo secret > f && chmod 000 f && echo open > g")).ExitCode.ShouldBe(0);
        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);

        var response = await client.GetAsync(Files("f"));
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<Problem>())!.Title.ShouldBe("That file can't be read.");
        (await client.GetFromJsonAsync<FileContent>(Files("g")))!.Text.ShouldBe("open\n");   // control
    }

    [Fact]
    public async Task a_symlink_out_of_the_workspace_reads_only_the_sandbox_image()
    {
        (await Run("ln -s /etc/meshstead-sandbox-image inside; ln -s /run/podman/podman.sock sock; ln -s /data data")).ExitCode.ShouldBe(0);
        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);

        var inside = await client.GetFromJsonAsync<FileContent>(Files("inside"));
        inside!.Text.ShouldBe("meshstead-sandbox-runtime\n");
        (await client.GetAsync(Files("sock"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync($"/v1/workspaces/{_key}/entries?path=data")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task a_file_with_nuls_reads_as_binary_and_text_reads_as_text()
    {
        (await Run("printf 'a\\000b' > nul.bin; printf 'caf\\303\\251\\n' > text.txt")).ExitCode.ShouldBe(0);
        await using var host = await podman.StartHostAsync(_prefix);
        var client = PodmanFixture.Client(host);

        var binary = await client.GetFromJsonAsync<FileContent>(Files("nul.bin"));
        binary!.Binary.ShouldBeTrue();
        binary.Size.ShouldBe(3);
        var text = await client.GetFromJsonAsync<FileContent>(Files("text.txt"));
        text!.Binary.ShouldBeFalse();
        text.Text.ShouldBe("café\n");
    }

    private string Files(string path) => $"/v1/workspaces/{_key}/files?path={Uri.EscapeDataString(path)}";

    private Task<RunResult> Run(string command) => PodmanFixture.Bash(_runner, _key, command);

    private sealed record Problem(string? Title, int? Status);
}
