using System.Net;
using System.Net.Http.Json;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.TestSupport.SandboxContract;

/// <summary>
/// Undo points through the run and restore routes: one is made by the first command of a turn that asks for it and found by the next;
/// a restore puts the files back and keeps the state it replaced as the "before undo" copy, which a second restore (a redo) puts back;
/// only the newest <see cref="ContractFixture.KeepCheckpoints"/> are kept; a deleted one is gone.
/// </summary>
public abstract class CheckpointContract : IAsyncLifetime
{
    private ContractFixture _sandbox = null!;

    protected abstract Task<ContractFixture> StartAsync();

    protected ContractFixture Sandbox => _sandbox;

    public async ValueTask InitializeAsync() => _sandbox = await StartAsync();
    public async ValueTask DisposeAsync() => await _sandbox.DisposeAsync();

    private static string NewCheckpoint() => CheckpointId.ForTurn(Guid.NewGuid());

    [Fact]
    public async Task a_checkpoint_is_made_once_and_then_found()
    {
        var key = ContractFixture.NewKey("person");
        var x = NewCheckpoint();
        (await Sandbox.RunAsync(key, "echo a > f", checkpoint: x)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Sandbox.RunAsync(key, "echo b > f", checkpoint: x)).Checkpoint.ShouldBe(CheckpointState.Existing);
        (await Sandbox.RunAsync(key, "echo c > f")).Checkpoint.ShouldBe(CheckpointState.None);
    }

    [Fact]
    public async Task a_restore_puts_the_files_back_and_a_redo_undoes_it()
    {
        var key = ContractFixture.NewKey("person");
        var x = NewCheckpoint();
        (await Sandbox.RunAsync(key, "echo a > f")).ExitCode.ShouldBe(0);
        (await Sandbox.RunAsync(key, "echo b > f && echo new > g", checkpoint: x)).Checkpoint.ShouldBe(CheckpointState.Created);

        (await Sandbox.RestoreAsync(key, x)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Sandbox.RunAsync(key, "cat f; test -e g || echo no-g")).Stdout.ShouldBe("a\nno-g\n");

        // The before-undo copy holds what the restore replaced.
        (await Sandbox.RestoreAsync(key, CheckpointId.BeforeUndoOf(x))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Sandbox.RunAsync(key, "cat f g")).Stdout.ShouldBe("b\nnew\n");
        // A redo drops the copy once used.
        (await Sandbox.RestoreAsync(key, CheckpointId.BeforeUndoOf(x))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task a_checkpoint_that_is_not_there_is_not_found_and_changes_nothing()
    {
        var key = ContractFixture.NewKey("person");
        (await Sandbox.RunAsync(key, "echo a > f")).ExitCode.ShouldBe(0);
        (await Sandbox.RestoreAsync(key, NewCheckpoint())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Sandbox.RunAsync(key, "cat f")).Stdout.ShouldBe("a\n");
    }

    [Fact]
    public async Task only_the_newest_are_kept()
    {
        var key = ContractFixture.NewKey("person");
        var made = new List<string>();
        for (var i = 0; i <= ContractFixture.KeepCheckpoints; i++)
        {
            var x = NewCheckpoint();
            (await Sandbox.RunAsync(key, $"echo {i} > f", checkpoint: x)).Checkpoint.ShouldBe(CheckpointState.Created);
            made.Add(x);
        }

        (await Sandbox.RestoreAsync(key, made[0])).StatusCode.ShouldBe(HttpStatusCode.NotFound, "the oldest was kept");
        (await Sandbox.RestoreAsync(key, made[1])).StatusCode.ShouldBe(HttpStatusCode.NoContent);   // control: the next is there
        (await Sandbox.RunAsync(key, "cat f")).Stdout.ShouldBe("0\n");
    }

    [Fact]
    public async Task a_deleted_checkpoint_is_gone()
    {
        var key = ContractFixture.NewKey("person");
        var (x, y) = (NewCheckpoint(), NewCheckpoint());
        (await Sandbox.RunAsync(key, "echo a > f", checkpoint: x)).Checkpoint.ShouldBe(CheckpointState.Created);
        (await Sandbox.RunAsync(key, "echo b > f", checkpoint: y)).Checkpoint.ShouldBe(CheckpointState.Created);

        using var deleted = await Sandbox.Client.PostAsJsonAsync($"/v1/workspaces/{key}/checkpoints/delete", new DeleteCheckpointsRequest([x]));
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Sandbox.RestoreAsync(key, x)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await Sandbox.RestoreAsync(key, y)).StatusCode.ShouldBe(HttpStatusCode.NoContent);   // control: the other is still there
        // The next command that asks for the deleted one makes it again.
        (await Sandbox.RunAsync(key, "true", checkpoint: x)).Checkpoint.ShouldBe(CheckpointState.Created);
    }
}
