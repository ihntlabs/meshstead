using System.Net;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.TestSupport.SandboxContract;

/// <summary>
/// A command's exit code, its output and its input, in every kind of workspace, through the run route. A backend's suite derives
/// from this with its own <see cref="StartAsync"/>.
/// </summary>
public abstract class ExecContract : IAsyncLifetime
{
    private ContractFixture _sandbox = null!;

    /// <summary>The sandbox under test, started for this row.</summary>
    protected abstract Task<ContractFixture> StartAsync();

    protected ContractFixture Sandbox => _sandbox;

    public async ValueTask InitializeAsync() => _sandbox = await StartAsync();
    public async ValueTask DisposeAsync() => await _sandbox.DisposeAsync();

    public static TheoryData<string> Kinds => ["person", "room", "scratch"];

    [Theory]
    [MemberData(nameof(Kinds), MemberType = typeof(ExecContract))]
    public async Task the_exit_code_comes_back(string kind)
    {
        var result = await Sandbox.RunAsync(ContractFixture.NewKey(kind), "exit 3");
        result.ExitCode.ShouldBe(3);
        result.End.ShouldBe(RunEnd.Exited);
        (await Sandbox.RunAsync(ContractFixture.NewKey(kind), "true")).ExitCode.ShouldBe(0);   // control
    }

    [Theory]
    [MemberData(nameof(Kinds), MemberType = typeof(ExecContract))]
    public async Task stdout_and_stderr_come_back_apart(string kind)
    {
        var result = await Sandbox.RunAsync(ContractFixture.NewKey(kind), "printf 'out\\n'; printf 'err\\n' >&2");
        result.Stdout.ShouldBe("out\n");
        result.Stderr.ShouldBe("err\n");
        result.OutputCut.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Kinds), MemberType = typeof(ExecContract))]
    public async Task stdin_reaches_the_command_and_ends(string kind)
    {
        // cat returns only once its input has ended: a stdin that is never closed would hold the row to its timeout.
        var result = await Sandbox.RunAsync(ContractFixture.NewKey(kind), "cat; echo end", seconds: 30, stdin: "line one\nline two\n");
        result.Stdout.ShouldBe("line one\nline two\nend\n");
        result.End.ShouldBe(RunEnd.Exited);
    }

    [Fact]
    public async Task a_command_of_32000_bytes_runs_and_one_byte_more_is_refused()
    {
        var key = ContractFixture.NewKey("person");
        const string head = "echo ok #";
        var command = head + new string('x', SandboxLimits.MaxCommandBytes - head.Length);
        System.Text.Encoding.UTF8.GetByteCount(command).ShouldBe(32_000);

        var result = await Sandbox.RunAsync(key, command);
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("ok\n");

        using var over = await Sandbox.PostRunAsync(key, command + "x");
        over.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// Output a command writes a piece at a time, on both streams, is put back together in order. A backend that buffers the output to the
    /// end passes this too: it does not show that output is streamed (the zip route's streaming is <c>RunStreamedAsync</c>'s, not the run route's).
    /// </summary>
    [Fact]
    public async Task output_written_in_pieces_is_put_back_together_in_order()
    {
        var result = await Sandbox.RunAsync(ContractFixture.NewKey("person"),
            "for i in 1 2 3 4 5; do echo $i; echo e$i >&2; sleep 0.2; done");
        result.Stdout.ShouldBe("1\n2\n3\n4\n5\n");
        result.Stderr.ShouldBe("e1\ne2\ne3\ne4\ne5\n");
    }
}
