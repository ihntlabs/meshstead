using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// Copying a file out of a workspace through the service's export route, on real rootless Podman. The path is from the
/// workspace's root. The export never follows a link, at any segment of the path; each refusal carries its control.
/// </summary>
[Collection("podman")]
public sealed class ExportTests(PodmanFixture podman) : IAsyncLifetime
{
    private const string IsALink = "That is a link. Links aren't followed: share the file itself.";
    private const string NotAFile = "That is not a file.";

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
    public async Task a_regular_file_in_outputs_is_exported_byte_for_byte()
    {
        // 3 MB of every byte value, so NULs and invalid UTF-8 throughout, and a file of no size.
        var made = await Run("mkdir outputs && python3 -c \"import sys; sys.stdout.buffer.write(bytes(range(256)) * 12288)\" > outputs/blob.bin " +
            "&& : > outputs/empty && sha256sum outputs/blob.bin");
        made.ExitCode.ShouldBe(0, made.Stderr);
        var expected = made.Stdout.Split(' ')[0];

        using var response = await _client.GetAsync(Export("outputs/blob.bin", SandboxLimits.MaxExportBytes));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/octet-stream");
        response.Content.Headers.ContentLength.ShouldBe(3_145_728);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        bytes.Length.ShouldBe(3_145_728);
        Convert.ToHexStringLower(SHA256.HashData(bytes)).ShouldBe(expected);

        (await _client.GetByteArrayAsync(Export("outputs/empty"))).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_link_in_outputs_that_points_outside_is_not_followed()
    {
        (await Run("mkdir outputs && echo secret > secret.txt && ln -s /etc/passwd outputs/p && ln -s ../secret.txt outputs/s " +
            "&& echo fine > outputs/ok.txt")).ExitCode.ShouldBe(0);

        foreach (var link in new[] { "p", "s" })
            await ShouldRefuse(Export("outputs/" + link), IsALink, link);
        // Control: the file beside them exports.
        (await _client.GetStringAsync(Export("outputs/ok.txt"))).ShouldBe("fine\n");
    }

    [Fact]
    public async Task a_link_at_the_first_segment_is_refused()
    {
        // outputs -> . : outputs/ok.txt would be the workspace's own ok.txt, reached through a link.
        (await Run("echo fine > ok.txt && ln -s . outputs")).ExitCode.ShouldBe(0);
        await ShouldRefuse(Export("outputs/ok.txt"), IsALink);
        // The same file asked for by its own path, at the workspace's root, exports.
        (await _client.GetStringAsync(Export("ok.txt"))).ShouldBe("fine\n");

        // Control: a real outputs/ with the same file exports.
        (await Run("rm outputs && mkdir outputs && echo fine > outputs/ok.txt")).ExitCode.ShouldBe(0);
        (await _client.GetStringAsync(Export("outputs/ok.txt"))).ShouldBe("fine\n");
    }

    [Fact]
    public async Task a_link_in_a_middle_segment_is_refused()
    {
        (await Run("mkdir -p outputs/real private && echo private > private/x.txt && echo fine > outputs/real/x.txt " +
            "&& ln -s ../private outputs/sub")).ExitCode.ShouldBe(0);
        await ShouldRefuse(Export("outputs/sub/x.txt"), IsALink);
        // Control: the same file name under a real folder exports.
        (await _client.GetStringAsync(Export("outputs/real/x.txt"))).ShouldBe("fine\n");
    }

    [Fact]
    public async Task a_fifo_is_refused_not_a_hang()
    {
        // A Unix socket too: opening one fails with ENXIO before fstat can look at it.
        var made = await Run("mkdir -p outputs/d && mkfifo outputs/p && echo text > outputs/f && " +
            "python3 -c \"import socket; socket.socket(socket.AF_UNIX).bind('outputs/s')\" && test -S outputs/s");
        made.ExitCode.ShouldBe(0, made.Stderr);

        foreach (var path in new[] { "p", "d", "s" })
        {
            var clock = Stopwatch.StartNew();
            await ShouldRefuse(Export("outputs/" + path), NotAFile, path);
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), path);
        }
        // Control: a regular file next to them exports.
        (await _client.GetStringAsync(Export("outputs/f"))).ShouldBe("text\n");
    }

    [Fact]
    public async Task a_name_too_long_for_the_filesystem_is_a_bad_path()
    {
        (await Run("mkdir outputs && echo text > outputs/f")).ExitCode.ShouldBe(0);
        // 200 characters, within the route's own check, but 400 bytes in UTF-8: past the filesystem's 255.
        var tooLong = new string('\u00E9', 200);

        await ShouldRefuse(Export(tooLong), SandboxPath.TooLong);
        await ShouldRefuse(Export($"{tooLong}/f"), SandboxPath.TooLong, "as a folder");
        // Control: a regular file with a short name exports.
        (await _client.GetStringAsync(Export("outputs/f"))).ShouldBe("text\n");
    }

    [Fact]
    public async Task a_file_over_max_is_refused_before_it_is_read()
    {
        (await Run("mkdir outputs && head -c 1001 /dev/zero > outputs/big && head -c 1000 /dev/zero > outputs/fits")).ExitCode.ShouldBe(0);

        await ShouldRefuse(Export("outputs/big", 1_000), "The file is larger than the most that can be shared.");
        // Control: a file of exactly max exports whole.
        (await _client.GetByteArrayAsync(Export("outputs/fits", 1_000))).Length.ShouldBe(1_000);

        // Before it is read: the script stops on the size alone and copies none of it (the API's own size check, behind
        // it, would hide a script that copied it first).
        var big = await _runner.RunRawAsync(Spec(["outputs", "big"], 1_000), CancellationToken.None);
        big.ExitCode.ShouldBe(ExportArgv.TooLarge, big.Stderr);
        big.Stdout.Length.ShouldBe(0);
        var fits = await _runner.RunRawAsync(Spec(["outputs", "fits"], 1_000), CancellationToken.None);
        fits.ExitCode.ShouldBe(0, fits.Stderr);
        fits.Stdout.Length.ShouldBe("1000\n".Length + 1_000);
    }

    /// <summary>
    /// <c>-S</c> (no <c>site</c>) and <c>-I</c> (which implies <c>-s</c>, no user site) each keep the user site off, so this
    /// goes red only when both are dropped. <c>-I</c>'s other guards (no <c>PYTHON*</c> variables, no working folder on
    /// <c>sys.path</c>) aren't behaviourally testable with the script's imports, which are all builtin or frozen; <c>-I</c>
    /// is kept, pinned by the argv, as a defence against future imports.
    /// </summary>
    [Fact]
    public async Task a_planted_usercustomize_does_not_run_because_the_user_site_is_off()
    {
        // The agent owns $HOME (/workspace), so it can plant code in Python's user site-packages.
        var plant = await Run(
            "mkdir -p \"$(python3 -c 'import site; print(site.getusersitepackages())')\" && " +
            "for d in /workspace/.local/lib/python3*/site-packages; do echo 'print(\"PLANTED\")' > \"$d/usercustomize.py\"; done && " +
            "mkdir outputs && printf 'exact bytes\\n' > outputs/a.txt");
        plant.ExitCode.ShouldBe(0, plant.Stderr);

        // Control: a python3 in that workspace with the user site on (the seal's PYTHONNOUSERSITE=1 taken away) runs it.
        (await Run("env -u PYTHONNOUSERSITE python3 -c pass")).Stdout.ShouldContain("PLANTED");

        var bytes = await _client.GetByteArrayAsync(Export("outputs/a.txt"));
        System.Text.Encoding.UTF8.GetString(bytes).ShouldBe("exact bytes\n");
    }

    private static readonly long DefaultMax = 1_000_000;

    private string Export(string path, long? max = null) =>
        $"/v1/workspaces/{_key}/exports?{ExportQuery.Path}={Uri.EscapeDataString(path)}&{ExportQuery.Max}={max ?? DefaultMax}";

    private async Task ShouldRefuse(string url, string title, string? because = null)
    {
        using var response = await _client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"{because}: {body}");
        System.Text.Json.JsonSerializer.Deserialize<Problem>(body, System.Text.Json.JsonSerializerOptions.Web)!.Title.ShouldBe(title, because);
    }

    private RunSpec Spec(string[] segments, long max) =>
        new(_key, ExportArgv.For(segments, max), null, TimeSpan.FromSeconds(SandboxLimits.ExportSeconds), 21 + (int)max + 1, null);

    private Task<RunResult> Run(string command) => PodmanFixture.Bash(_runner, _key, command);

    private sealed record Problem(string? Title, int? Status);
}
