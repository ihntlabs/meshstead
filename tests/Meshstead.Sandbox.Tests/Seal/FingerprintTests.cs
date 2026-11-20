using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The workspace fingerprint on real rootless Podman: what reading leaves alone and what every kind of change moves, the
/// fingerprint the call that makes a checkpoint carries, and the bounds past which there is none.
/// </summary>
[Collection("podman")]
public sealed class FingerprintTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey();
    private ContainerSandboxRunner _runner = null!;

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix);
    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    private const string Tree =
        "mkdir -p src/deep/er && echo one > a.txt && echo two > src/b.txt && echo three > src/deep/er/c.txt && ln -s a.txt link && mkdir empty";

    [Fact]
    public async Task reading_leaves_the_fingerprint_as_it_was()
    {
        await Made(Tree);
        var before = await Fingerprint();

        await Ran("ls -la; ls -R src; cat a.txt src/b.txt src/deep/er/c.txt; cat link; find . -type f | wc -l; stat a.txt; head -c 1 src/b.txt; true");
        // Run twice, a second apart: a fingerprint is not just "now".
        await Task.Delay(1100);
        await Ran("cat a.txt; ls");

        (await Fingerprint()).ShouldBe(before);
    }

    [Theory]
    [InlineData("echo changed > a.txt")]                   // a write, to the same size
    [InlineData("echo more >> src/deep/er/c.txt")]          // an append, deep down
    [InlineData("rm src/b.txt")]                            // a delete
    [InlineData("chmod 600 a.txt")]                         // a mode
    [InlineData("mkdir src/new")]                           // a new empty folder
    [InlineData("touch src/deep/er/planted")]               // a new empty file in a nested folder
    [InlineData("ln -sfn src/b.txt link")]                  // a symlink pointed elsewhere
    [InlineData("rmdir empty")]                             // an empty folder removed
    [InlineData("mv a.txt z.txt")]                          // a rename
    [InlineData("t=$(stat -c %y a.txt); echo ONE > a.txt; touch -d \"$t\" a.txt")]   // new content, same size, mtime put back
    public async Task every_kind_of_change_moves_it(string change)
    {
        await Made(Tree);
        var before = await Fingerprint();

        await Ran(change);

        (await Fingerprint()).ShouldNotBe(before, change);
    }

    [Fact]
    public async Task the_call_that_makes_the_checkpoint_carries_the_fingerprint_from_before_its_command()
    {
        await Made(Tree);
        var before = await Fingerprint();
        var id = CheckpointId.ForTurn(Guid.NewGuid());

        var first = await Run("echo changed > a.txt", id);
        first.Checkpoint.ShouldBe(CheckpointState.Created);
        first.Fingerprint.ShouldBe(before);
        // Taken before the command ran: the workspace has moved on since.
        (await Fingerprint()).ShouldNotBe(before);

        // Only the call that made it: a later one finds it, and carries none.
        var second = await Run("ls", id);
        second.Checkpoint.ShouldBe(CheckpointState.Existing);
        second.Fingerprint.ShouldBeNull();
        // Control: a call with no checkpoint carries none either.
        (await Run("ls")).Fingerprint.ShouldBeNull();
    }

    [Fact]
    public async Task the_fingerprint_takes_none_of_the_commands_time()
    {
        // A slow fingerprint (a big workspace) as the first call of a turn makes its checkpoint: 3 s of it, in a 4 s request.
        var slow = await podman.StartRunnerAsync(_prefix, delays: new SlowFingerprint(TimeSpan.FromSeconds(3)));
        var id = CheckpointId.ForTurn(Guid.NewGuid());

        var result = await slow.RunAsync(new RunSpec(_key, ["bash", "-lc", "sleep 2; echo ran"], null, TimeSpan.FromSeconds(4),
            SandboxLimits.MaxOutputBytes, id), CancellationToken.None);

        result.Checkpoint.ShouldBe(CheckpointState.Created);
        result.Fingerprint.ShouldNotBeNull();
        (result.End, result.ExitCode, result.Stdout).ShouldBe((RunEnd.Exited, 0, "ran\n"));
    }

    [Fact]
    public async Task more_entries_than_the_cap_is_no_fingerprint()
    {
        await Made("mkdir many && touch many/f{1..30}");   // 32 entries with /workspace and many/
        var capped = await podman.StartRunnerAsync(_prefix, configure: s => s.FingerprintEntries = 31);
        (await capped.FingerprintAsync(_key, CancellationToken.None)).ShouldBeNull();

        // Control: at the cap it is there, and it is the same one an uncapped runner takes.
        var atCap = await podman.StartRunnerAsync(_prefix, configure: s => s.FingerprintEntries = 32);
        (await atCap.FingerprintAsync(_key, CancellationToken.None)).ShouldBe(await Fingerprint());
    }

    [Fact]
    public async Task out_of_time_is_no_fingerprint()
    {
        await Made("mkdir many && cd many && for d in $(seq 1 80); do mkdir $d && (cd $d && touch $(seq 1 500)); done");
        // The container is up, so the time is the fingerprint's own: 40,000 entries, several times the 40 ms budget even on the
        // workspace's two CPUs (20,000 took about 70 ms on one, and finished inside 40 ms once under the full suite).
        await Ran("true");
        var hurried = await podman.StartRunnerAsync(_prefix, configure: s => s.FingerprintMilliseconds = 40);
        (await hurried.FingerprintAsync(_key, CancellationToken.None)).ShouldBeNull();

        // Control: given the usual time, the same workspace has one. And nothing was left running.
        (await Fingerprint()).ShouldNotBeNull();
        (await Ran("ps -eo args | grep -c '^find /workspace' || true")).Stdout.ShouldBe("0\n");
    }

    [Fact]
    public async Task a_folder_it_cannot_read_is_no_fingerprint()
    {
        await Made("mkdir locked && touch locked/f && chmod 000 locked");
        (await _runner.FingerprintAsync(_key, CancellationToken.None)).ShouldBeNull();

        // Control: readable again, it has one.
        await Ran("chmod 755 locked");
        (await Fingerprint()).ShouldNotBeNull();
    }

    private sealed class SlowFingerprint(TimeSpan delay) : IRunnerDelays
    {
        public Task BeforeContainerReadyAsync() => Task.CompletedTask;
        public Task BeforeSnapshotAsync() => Task.CompletedTask;
        public Task BeforeFingerprintAsync() => Task.Delay(delay);
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    private async Task<string> Fingerprint()
    {
        var value = await _runner.FingerprintAsync(_key, CancellationToken.None);
        value.ShouldNotBeNull();
        value.ShouldMatch("^[0-9a-f]{64}$");
        return value;
    }

    private async Task Made(string command) => await Ran(command);

    private async Task<RunResult> Ran(string command)
    {
        var result = await Run(command);
        result.ExitCode.ShouldBe(0, result.Stderr);
        return result;
    }

    private Task<RunResult> Run(string command, string? checkpoint = null) =>
        _runner.RunAsync(new RunSpec(_key, ["bash", "-lc", command], null, TimeSpan.FromSeconds(60), SandboxLimits.MaxOutputBytes, checkpoint),
            CancellationToken.None);
}
