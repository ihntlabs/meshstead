using System.Diagnostics;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// <see cref="UsageArgv"/> without an engine: its line is read strictly, and its script, run here by the host's python3
/// against a folder of the test's own, never lets a total run past what the line can carry.
/// </summary>
public sealed class UsageArgvTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("usage-argv-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static RunResult Ran(string stdout, int exit = 0, RunEnd end = RunEnd.Exited, bool cut = false) => new(exit, stdout, "", end, cut);

    [Fact]
    public void the_argv_is_the_fixed_script_and_the_cap()
    {
        UsageArgv.For().ShouldBe(["/usr/bin/python3", "-I", "-S", "-c", UsageArgv.Script, "200000"]);
        UsageArgv.For(31).Last().ShouldBe("31");
        Should.Throw<ArgumentOutOfRangeException>(() => UsageArgv.For(0));
    }

    [Theory]
    [InlineData("0 0 0\n", 0L, 0L, false)]
    [InlineData("3 10 1\n", 3L, 10L, true)]
    [InlineData("200000 999999999999999999 0\n", 200000L, 999_999_999_999_999_999L, false)]   // the most the script prints
    public void a_usage_line_is_read(string line, long files, long bytes, bool cut) =>
        UsageArgv.Read(Ran(line)).ShouldBe(new WorkspaceUsage(files, bytes, cut));

    [Theory]
    [InlineData("1 1000000000000000000 0\n")]   // 19 digits: more than the script ever prints
    [InlineData("1 1 2\n")]
    [InlineData("1 1\n")]
    [InlineData("1 1 0")]
    [InlineData("-1 1 0\n")]
    [InlineData("1 1 0\nextra\n")]
    [InlineData("")]
    public void anything_else_is_not_a_usage_line(string line) => UsageArgv.Read(Ran(line)).ShouldBeNull();

    [Fact]
    public void a_run_that_did_not_end_cleanly_has_no_usage()
    {
        UsageArgv.Read(Ran("1 1 0\n", exit: 1)).ShouldBeNull();
        UsageArgv.Read(Ran("1 1 0\n", end: RunEnd.TimedOut)).ShouldBeNull();
        UsageArgv.Read(Ran("1 1 0\n", cut: true)).ShouldBeNull();
        UsageArgv.Read(Ran("1 1 0\n")).ShouldBe(new WorkspaceUsage(1, 1, false));   // control
    }

    [Fact]
    public async Task the_script_never_prints_a_total_the_line_cannot_carry()
    {
        File.WriteAllBytes(Path.Combine(_root, "a"), new byte[75]);
        File.WriteAllBytes(Path.Combine(_root, "b"), new byte[75]);

        // As written: 150 bytes. Control for the substitution below.
        (await RunScriptAsync(UsageArgv.Script)).ShouldBe("2 150 0");

        // The ceiling brought down to 100 so two small files can reach it: the total stops there, not at 150.
        const string ceiling = "10**18 - 1";
        UsageArgv.Script.ShouldContain(ceiling);
        (await RunScriptAsync(UsageArgv.Script.Replace(ceiling, "100"))).ShouldBe("2 100 0");
    }

    private async Task<string> RunScriptAsync(string script)
    {
        // The script's root is /workspace; here it is the test's own folder.
        const string root = "\"/workspace\"";
        script.ShouldContain(root);
        using var python = Process.Start(new ProcessStartInfo("python3")
        {
            ArgumentList = { "-I", "-S", "-c", script.Replace(root, $"\"{_root}\""), "1000" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = await python.StandardOutput.ReadToEndAsync();
        var stderr = await python.StandardError.ReadToEndAsync();
        await python.WaitForExitAsync();
        python.ExitCode.ShouldBe(0, stderr);
        return stdout.TrimEnd('\n');
    }
}
