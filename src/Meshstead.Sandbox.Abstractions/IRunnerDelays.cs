namespace Meshstead.Sandbox.Abstractions;

/// <summary>
/// The one seam tests use to make a container start or a snapshot slow, or to pause a command at a point where it races
/// another call. Nothing else in the runner is stubbed.
/// </summary>
public interface IRunnerDelays
{
    /// <summary>Before the workspace's container is made ready. Counts against the request's budget.</summary>
    Task BeforeContainerReadyAsync();
    /// <summary>Before each checkpoint snapshot: a turn's first change, and a restore's "before undo" copy.</summary>
    Task BeforeSnapshotAsync();
    /// <summary>In a restore, after its "before undo" snapshot (when it takes one) and before the workspace is emptied.</summary>
    Task BeforeRestoreAsync() => Task.CompletedTask;
    /// <summary>After a command has found nothing holding new commands out, and before it waits for its workspace's lock.</summary>
    Task BeforeWorkspaceLockAsync() => Task.CompletedTask;
    /// <summary>After a command that was not timed out has been read as exiting 137, before what killed it is decided.</summary>
    Task AfterKilledExitAsync() => Task.CompletedTask;
    /// <summary>Right after a new workspace container has started, under its key's lock, before a person's own is given its folders.</summary>
    Task AfterContainerStartAsync() => Task.CompletedTask;
    /// <summary>Between a microVM's spawn and its first Hello, under its key's lock. Counts against the Hello's own bound.</summary>
    Task BeforeHelloAsync() => Task.CompletedTask;
    /// <summary>After a microVM's VMM has been reaped, before its end is logged by cause. Tests hold it while the machine gets a new VMM.</summary>
    Task BeforeEndLoggedAsync() => Task.CompletedTask;
    /// <summary>
    /// At each step of a copy of a microVM's workspace (an undo point, a restore), under its key's lock. A hold at <see cref="CopyStep.Ready"/>
    /// counts against the copy's bound (it keeps a copy running); one at a later step does not (a test stops the service there).
    /// </summary>
    Task AtCopyStepAsync(CopyStep step) => Task.CompletedTask;
}

/// <summary>The steps of a copy of a microVM's workspace (<see cref="IRunnerDelays.AtCopyStepAsync"/>).</summary>
public enum CopyStep
{
    /// <summary>The guest's workspace is frozen (or its machine is not running), and nothing is copied yet.</summary>
    Ready,
    /// <summary>The copy is in its <c>.partial</c> file.</summary>
    Copied,
    /// <summary>The <c>.partial</c> file is on the disk.</summary>
    Synced,
    /// <summary>The copy has its own name.</summary>
    Renamed,
    /// <summary>The folder of the copy's own name is on the disk (tried after every rename, a fault at an earlier step never skips it).</summary>
    Fsynced,
    /// <summary>A restore's "before undo" hard link has its own name (the workspace image and the undo point share an inode).</summary>
    Linked,
}

public sealed class NoRunnerDelays : IRunnerDelays
{
    public Task BeforeContainerReadyAsync() => Task.CompletedTask;
    public Task BeforeSnapshotAsync() => Task.CompletedTask;
}
