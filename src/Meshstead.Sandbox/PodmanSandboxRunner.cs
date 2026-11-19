using System.Globalization;
using System.Reflection;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

/// <summary>
/// Runs commands as execs in the workspace's sealed container on rootless Podman, through the engine's
/// Docker-compatible API. Its startup checks (as a hosted service) refuse any engine but rootless Podman that can apply
/// the memory and pids limits. Nothing a command carries, and nothing it prints, is logged.
/// </summary>
sealed class PodmanSandboxRunner(
    IDockerClient docker,
    IOptions<SandboxSettings> options,
    IEngineInfo engine,
    EgressSockets egress,
    IRunnerDelays delays,
    TimeProvider time,
    ILogger<PodmanSandboxRunner> log) : ISandboxRunner, IHostedService
{
    public const string Unreachable =
        "The container engine at Sandbox:Endpoint can't be reached. The sandbox needs rootless Podman's API socket: as the sandbox user, run systemctl --user enable --now podman.socket, and set Sandbox:Endpoint to that socket (unix:///run/user/<uid>/podman/podman.sock).";
    public const string NotPodman =
        "The engine at Sandbox:Endpoint is not Podman. The sandbox runs only on rootless Podman: install it (Debian/Ubuntu: sudo apt install podman uidmap passt), run systemctl --user enable --now podman.socket as the sandbox user, and set Sandbox:Endpoint to that socket.";
    public const string NotRootless =
        "Podman at Sandbox:Endpoint runs as root. The sandbox runs only on rootless Podman: set Sandbox:Endpoint to the sandbox user's own socket (as that user: systemctl --user enable --now podman.socket; unix:///run/user/<uid>/podman/podman.sock).";
    public const string NoLimits =
        "Rootless Podman can't apply the sandbox's memory and pids limits: the cgroup controllers are not delegated to the sandbox user. Delegate them (a systemd drop-in for user@.service with Delegate=memory pids cpu), then log the sandbox user in again.";
    public const string CpuNotEnforced = "The CPU limit is not enforced: the cpu controller is not delegated to the sandbox user.";
    public const string NoSharedDirectory = "Sandbox:SharedDirectory is required when Sandbox:Endpoint is not a unix socket.";

    public static string HostDirectoryNotFull(string value) =>
        $"Sandbox:SharedDirectoryOnHost must be a full path (it starts with /), not {value}.";

    /// <summary>The image label the runtime image's forwarder comes with (<c>deploy/sandbox-runtime.Dockerfile</c>).</summary>
    public const string ForwarderLabel = "meshstead.egress-forwarder";

    public static string NoForwarder(string image) => $"The runtime image {image} has no network forwarder. Rebuild it as the sandbox user (see the README).";

    public static string ProfileNotWritable(string folder) =>
        $"The sandbox can't write its seccomp profile into {folder}. Sandbox:SharedDirectory must be a folder the service can write; under Docker Compose it is the Podman socket's folder, mounted read-write at /run/podman.";

    /// <summary>
    /// Prints the process group id as seen inside the container and, after a space, the container's count of memory
    /// kills so far (<see cref="MemoryEvents"/>; left out when it can't be read), then becomes GNU timeout, which makes
    /// itself the leader of a new process group and signals that whole group: <c>$0</c> is the time left, <c>"$@"</c> the
    /// command. The count is read with builtins only, so it forks nothing.
    /// Its KILL after the grace reaches only a command that outlived TERM itself: when the command dies on TERM, timeout
    /// exits at once, and a child that ignored TERM is left to <see cref="GroupKiller"/>.
    /// </summary>
    internal const string Wrapper =
        "o=; [ -r " + MemoryEvents + " ] && while read -r k v; do [ \"$k\" = oom_kill ] && o=$v; done <" + MemoryEvents + "; " +
        "echo \"$$ $o\"; exec /usr/bin/timeout --signal=TERM --kill-after=2 \"$0\" \"$@\"";
    /// <summary>
    /// The container's own cgroup v2 memory events, as a process inside it sees them (the engine gives each container its
    /// own cgroup namespace). Its <c>oom_kill</c> line counts the processes the memory limit has killed in the container.
    /// </summary>
    internal const string MemoryEvents = "/sys/fs/cgroup/memory.events";
    /// <summary>
    /// Run by /bin/bash after a command was stopped by its timeout: waits up to the same 2 s grace for the rest of its
    /// process group (<c>$0</c>) to end on the TERM it was sent, then KILLs whatever of it is left. Returns at once for a
    /// group that is gone. Exits 0 when the group is gone or was sent KILL, non-zero when it could not be.
    /// It forks nothing: a command at the pids limit leaves no room for a fork, and a check that forked would read its own
    /// failed fork as "the group is gone" and skip the KILL. The poll and the KILL are bash's builtin kill, and the wait is
    /// a builtin read with a timeout on a fresh pty master, which nothing ever writes; if that read cannot wait, the grace
    /// only gets shorter, and the KILL still goes out.
    /// </summary>
    internal const string GroupKiller =
        "g=\"-$0\"; for i in {1..20}; do kill -0 -- \"$g\" 2>/dev/null || exit 0; read -t 0.1 _ 2>/dev/null </dev/ptmx; done; " +
        "kill -KILL -- \"$g\" 2>/dev/null || ! kill -0 -- \"$g\" 2>/dev/null";
    /// <summary>How GNU timeout ends when its TERM worked (124) or its KILL was needed (128 + 9).</summary>
    private const int TimeoutExit = 124, KilledExit = 137;
    /// <summary>A command given less than this is not started: timeout reads a duration of 0 as "no limit".</summary>
    private static readonly TimeSpan MinimumCommandTime = TimeSpan.FromMilliseconds(10);
    /// <summary>How long after its timeout an exec may still be running before its container is removed.</summary>
    internal static readonly TimeSpan Backstop = TimeSpan.FromSeconds(10);
    /// <summary>How long an abandoned command's process group has to end before its container is removed.</summary>
    private static readonly TimeSpan AbandonGrace = TimeSpan.FromSeconds(5);
    /// <summary>How long the engine has to report a finished exec's exit code.</summary>
    private static readonly TimeSpan ExitCodeWait = TimeSpan.FromSeconds(5);

    private static readonly string Version =
        typeof(PodmanSandboxRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    private readonly SandboxSettings _settings = options.Value;
    private IReadOnlyList<string> _warnings = [];
    private SealFlags? _seal;
    private WorkspaceContainers? _containers;
    private Checkpoints? _checkpoints;

    internal SealFlags Seal => _seal ?? throw new InvalidOperationException("The sandbox runner has not started.");
    internal WorkspaceContainers Containers => _containers ?? throw new InvalidOperationException("The sandbox runner has not started.");
    internal Checkpoints Checkpoints => _checkpoints ?? throw new InvalidOperationException("The sandbox runner has not started.");
    /// <summary>The workspaces' network sockets (the tests look at them).</summary>
    internal EgressSockets Egress => egress;

    /// <summary>The startup checks. Each failure stops the host with a message that names the fix.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        EngineInfo info;
        try
        {
            info = await engine.GetAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(Unreachable, e);
        }
        if (!info.IsPodman) throw new InvalidOperationException(NotPodman);
        if (!info.Rootless) throw new InvalidOperationException(NotRootless);
        if (!info.MemoryLimit || !info.PidsLimit) throw new InvalidOperationException(NoLimits);
        if (!info.CpuLimit)
        {
            _warnings = [CpuNotEnforced];
            log.LogWarning(CpuNotEnforced);
        }
        var profile = WriteProfile();
        _seal = new SealFlags(_settings, info.CpuLimit, profile, egress);
        _containers = new WorkspaceContainers(docker, _settings, _seal, egress, delays, time, log);
        _checkpoints = new Checkpoints(docker, _settings, new HelperFlags(_settings, _seal), _containers, delays, time, log);
    }

    /// <summary>
    /// Writes the seccomp profile into the folder the service shares with Podman, and returns where it is on both sides.
    /// Each failure stops the host with a message that names the setting.
    /// </summary>
    private ProfileFile WriteProfile()
    {
        string directory;
        if (!string.IsNullOrEmpty(_settings.SharedDirectory))
            directory = Path.GetFullPath(_settings.SharedDirectory);
        else if (Uri.TryCreate(_settings.Endpoint, UriKind.Absolute, out var endpoint) && endpoint.Scheme == "unix"
                 && Path.GetDirectoryName(endpoint.LocalPath) is { Length: > 0 } socketFolder)
            directory = socketFolder;
        else
            throw new InvalidOperationException(NoSharedDirectory);

        var onHost = _settings.SharedDirectoryOnHost;
        if (string.IsNullOrEmpty(onHost)) onHost = directory;
        else if (!Path.IsPathFullyQualified(onHost)) throw new InvalidOperationException(HostDirectoryNotFull(onHost));

        var profile = new ProfileFile(SeccompProfile.Embedded, directory, onHost, log);
        try
        {
            profile.Write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(ProfileNotWritable(directory), e);
        }
        log.LogInformation("Seccomp profile written to {LocalPath}; Podman is given {HostPath}", profile.LocalPath, profile.HostPath);
        return profile;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    public void SetMachineFlag(string workspace, bool? containers) => Containers.SetContainers(workspace, containers);

    public async Task<SandboxStatus> StatusAsync(CancellationToken ct)
    {
        bool present;
        var containers = false;
        IReadOnlyList<string> warnings = _warnings;
        try
        {
            var image = await docker.Images.InspectImageAsync(_settings.Image, ct);
            warnings = [.. _warnings, .. ImageWarnings(_settings.Image, image)];
            // Containers need both: the image's nested Podman (meshstead.containers) and system paths that are all root's, without which a
            // room's machine keeps a read-only root and cannot store an image (the relaxed shape must never exist where it cannot work).
            containers = image.Config?.Labels is { } labels && labels.TryGetValue(ContainersLabel, out var value) && value == "1"
                && SealFlags.SystemPathsAreRoots(labels);
            present = true;
        }
        catch (DockerImageNotFoundException)
        {
            present = false;
        }
        catch (DockerApiException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            present = false;
        }
        if (_containers?.DiskWarning() is { } disk) warnings = [.. warnings, disk];
        var machine = new MachineInfo(_settings.MemoryMb, _settings.TotalMemoryMb, _settings.DiskWarnMb * 1024L * 1024, containers);
        return new SandboxStatus(Version, present, warnings, SandboxProtocol.Current, machine);
    }

    /// <summary>The image label of a runtime image that can run containers inside a machine (<c>deploy/sandbox-runtime.Dockerfile</c>).</summary>
    public const string ContainersLabel = "meshstead.containers";

    /// <summary>
    /// What <c>/status</c> says about the configured image, when it is there: that it has no forwarder (an image built before it), in
    /// which every shared or private workspace's container would end at once, its command missing.
    /// </summary>
    internal static IReadOnlyList<string> ImageWarnings(string image, ImageInspectResponse inspect) =>
        inspect.Config?.Labels is { } labels && labels.TryGetValue(ForwarderLabel, out var value) && value == "1" ? [] : [NoForwarder(image)];

    /// <summary>See <see cref="Sandbox.Checkpoints.RestoreAsync"/>: a failure throws <see cref="CheckpointFailedException"/>, with a fixed message.</summary>
    public Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct) => RestoreAsync(workspace, checkpoint, false, ct);

    /// <summary>See <see cref="Sandbox.Checkpoints.RestoreAsync"/>.</summary>
    public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) =>
        Checkpoints.RestoreAsync(workspace, checkpoint, replaceCopy, ct);

    public async Task<RunResult> RunAsync(RunSpec spec, CancellationToken ct) => (await RunToEndAsync(spec, ct)).Decoded();

    public async Task<RawRunResult> RunRawAsync(RunSpec spec, CancellationToken ct) => (await RunToEndAsync(spec, ct)).Raw();

    /// <summary>
    /// As <see cref="RunAsync"/>, with each piece of stdout handed to <paramref name="onStdout"/> as it is read, before the
    /// next is read: nothing is kept, so the command waits on a full pipe while the receiver is slow. Stderr is discarded.
    /// When <paramref name="onStdout"/> throws, the command is ended as an abandoned one is and this throws
    /// <see cref="OperationCanceledException"/>: a receiver that has failed is never told the run ended well.
    /// </summary>
    public async Task<StreamedRunEnd> RunStreamedAsync(RunSpec spec, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout, CancellationToken ct)
    {
        // A receiver that fails ends the run through the same token the core's own abandon uses.
        using var broken = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sink = new StdoutSink(onStdout, broken);
        var ended = await RunToEndAsync(spec, broken.Token, sink);
        // Defence in depth: the receiver failed, yet the run ended without taking the abandon path (the token's cancel
        // normally reaches the wait for the stream first, and that path throws).
        if (sink.Broken) throw new OperationCanceledException("The output could not be delivered.");
        // The engine's stream broke before its end: the command may have exited 0, but not everything it wrote was read,
        // so what was handed on is not its whole output.
        var end = sink.ReadFailed && (ended.End is RunEnd.Exited or RunEnd.OutOfMemory) ? RunEnd.Lost : ended.End;
        if (end != ended.End) log.LogWarning("The output stream of a command in {Workspace} broke before its end", spec.Workspace);
        return new StreamedRunEnd(ended.ExitCode, end, sink.Bytes);
    }

    private async Task<Ended> RunToEndAsync(RunSpec spec, CancellationToken ct, StdoutSink? sink = null)
    {
        var containers = Containers;
        var start = time.GetTimestamp();
        // Time spent on the checkpoint's fingerprint, which is not the request's.
        var aside = TimeSpan.Zero;
        TimeSpan Spent() => time.GetElapsedTime(start) - aside;
        // Every engine call on the run path is bounded by one of these two, each linked to the core's cancellation:
        // the budget until the command may have started, the budget plus the backstop from then on.
        using var budget = new CancellationTokenSource(spec.Timeout, time);
        using var deadline = new CancellationTokenSource(spec.Timeout + Backstop, time);
        using var untilBudget = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        using var untilDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        // Getting the container ready, and waiting for an exclusive that holds new commands out, count against the
        // request's budget; running out of it before the command starts starts nothing.
        var started = false;
        // A checkpoint asked for and not reached is one that was not made.
        var checkpoint = spec.Checkpoint is null ? CheckpointState.None : CheckpointState.Failed;
        string? fingerprint = null;
        try
        {
            await delays.BeforeContainerReadyAsync().WaitAsync(untilBudget.Token);
            // The checkpoint, against the same budget, before this command is counted in flight (so it never waits on
            // the command that asked for it). It throws only when the core gives up.
            if (spec.Checkpoint is not null)
                checkpoint = await Checkpoints.EnsureAsync(spec.Workspace, spec.Checkpoint, spec.Timeout - time.GetElapsedTime(start), ct);
            // Taken by the call that made the checkpoint, before its command runs: what the turn's files were when its undo
            // point was. The core compares it with the fingerprint when the turn ends. It has its own budget, outside the
            // request's: the request's clocks stop while it runs, so a big workspace never costs the command its time.
            if (checkpoint is CheckpointState.Created or CheckpointState.CreatedWhileBusy)
            {
                budget.CancelAfter(Timeout.InfiniteTimeSpan);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                var measuring = time.GetTimestamp();
                fingerprint = await FingerprintAsync(spec.Workspace, FingerprintLimit, ct);
                aside += time.GetElapsedTime(measuring);
                var remaining = spec.Timeout - Spent();
                budget.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                deadline.CancelAfter(remaining + Backstop > TimeSpan.Zero ? remaining + Backstop : TimeSpan.Zero);
            }
            var result = await containers.UseAsync(spec.Workspace, id =>
            {
                var left = spec.Timeout - Spent();
                if (spec.CommandLimit is { } limit && limit < left) left = limit;
                if (left < MinimumCommandTime) return Task.FromResult(NotStarted());
                ct.ThrowIfCancellationRequested();
                started = true;
                return ExecAsync(spec, id, left, ct, untilBudget.Token, untilDeadline.Token, sink);
            }, untilBudget.Token);
            return result with { Checkpoint = checkpoint, Fingerprint = fingerprint };
        }
        catch (OperationCanceledException) when (!started && !ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return NotStarted() with { Checkpoint = checkpoint, Fingerprint = fingerprint };
        }
    }

    /// <summary>
    /// Looks at the volume first, with the engine, and answers zero for a workspace that has none: running the script would
    /// make the volume and a container for a workspace that was never used (or was deleted).
    /// </summary>
    public async Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct)
    {
        if (!await Containers.VolumeExistsAsync(SandboxNames.WorkspaceVolume(_settings.Prefix, workspace), ct)) return new WorkspaceUsage(0, 0, false);
        var spec = new RunSpec(workspace, UsageArgv.For(_settings.FingerprintEntries), null, TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds), UsageOutputBytes, null);
        var result = await RunAsync(spec, ct);
        var usage = UsageArgv.Read(result);
        if (usage is null)
            log.LogWarning("No usage of {Workspace}: exit {ExitCode}, ended {End}", workspace, result.ExitCode, result.End);
        return usage ?? throw new InvalidOperationException("The workspace could not be measured.");
    }

    /// <summary>The bound of removing a deleted workspace's two volumes.</summary>
    private static readonly TimeSpan VolumeRemoveTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The usage line: three numbers of at most 18 digits, two spaces and a newline.</summary>
    private const int UsageOutputBytes = 64;

    public async Task StopAsync(string workspace, CancellationToken ct)
    {
        await Containers.PreemptAsync(workspace, () => Task.FromResult(0), ct);
        log.LogInformation("Stopped the container for {Workspace}", workspace);
    }

    public async Task DeleteWorkspaceAsync(string workspace, CancellationToken ct)
    {
        // The container goes first (after the commands in flight had RemoveTimeout to end); with it gone, nothing writes the
        // volumes. New commands are held out until both volumes are gone, then start on a fresh, empty workspace.
        await Containers.PreemptAsync(workspace, async () =>
        {
            // From here the delete runs to its end whatever the caller does, so it never leaves one volume of the two behind;
            // the engine has its own bound.
            using var bound = new CancellationTokenSource(VolumeRemoveTimeout, time);
            await Containers.RemoveVolumeAsync(SandboxNames.WorkspaceVolume(_settings.Prefix, workspace), bound.Token);
            await Containers.RemoveVolumeAsync(SandboxNames.CheckpointVolume(_settings.Prefix, workspace), bound.Token);
            // The container is confirmed gone (the preempt throws before this otherwise), and new commands are held out
            // until this returns: no container binds the folder while it goes. The hold keeps this tidy; what keeps it safe is
            // the use-time check in EnsureLockedAsync: a container made beside a closed socket answers 503 and is replaced at
            // its next command, since its key has no socket.
            await Containers.CloseSocketAsync(workspace);
            return 0;
        }, ct, WorkspaceContainers.RemoveTimeout);
        Checkpoints.Forget(workspace);
        Containers.ForgetScratch(workspace);
        log.LogInformation("Deleted the workspace {Workspace}", workspace);
    }

    public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) =>
        Checkpoints.DeleteAsync(workspace, ids, ct);

    private TimeSpan FingerprintLimit => TimeSpan.FromMilliseconds(_settings.FingerprintMilliseconds);

    public Task<string?> FingerprintAsync(string workspace, CancellationToken ct) => FingerprintAsync(workspace, FingerprintLimit, ct);

    /// <summary>
    /// The fingerprint, run as a command is in the workspace's container (waiting for it, its timeout and its process-group
    /// kill), all within <paramref name="limit"/>; null when it ran out of time, found too many entries, or failed. Nothing it
    /// prints is logged.
    /// </summary>
    private async Task<string?> FingerprintAsync(string workspace, TimeSpan limit, CancellationToken ct)
    {
        if (limit < MinimumCommandTime) return null;
        var start = time.GetTimestamp();
        using var budget = new CancellationTokenSource(limit, time);
        using var deadline = new CancellationTokenSource(limit + Backstop, time);
        using var untilBudget = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        using var untilDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var spec = new RunSpec(workspace, Fingerprints.Argv(_settings.FingerprintEntries), null, limit, Fingerprints.MaxOutputBytes, null);
        try
        {
            await delays.BeforeFingerprintAsync().WaitAsync(untilBudget.Token);
            var result = await Containers.UseAsync(workspace, id =>
            {
                var left = limit - time.GetElapsedTime(start);
                return left < MinimumCommandTime ? Task.FromResult(NotStarted()) : ExecAsync(spec, id, left, ct, untilBudget.Token, untilDeadline.Token);
            }, untilBudget.Token);
            var value = Fingerprints.Read(result.Decoded());
            if (value is null)
                log.LogInformation("No fingerprint of {Workspace}: exit {ExitCode}, ended {End}", workspace, result.ExitCode, result.End);
            return value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log.LogWarning("No fingerprint of {Workspace}: {ExceptionType}", workspace, e.GetType().Name);
            return null;
        }
    }


    /// <summary>The request's time ran out before the command started: nothing ran, so there is no exit code.</summary>
    private static Ended NotStarted() => new(null, -1, RunEnd.NotStarted);

    /// <summary>
    /// How a run ended, before its output becomes a <see cref="RunResult"/> (stdout decoded) or a <see cref="RawRunResult"/>
    /// (stdout as bytes). No output: nothing was started, or the engine never answered starting it. Made only once the
    /// output's reader has stopped. <see cref="Fingerprint"/> reaches only the decoded result: a raw run (an export) makes
    /// no checkpoint, so it never has one.
    /// </summary>
    private readonly record struct Ended(CapturedOutput? Output, int ExitCode, RunEnd End, CheckpointState Checkpoint = CheckpointState.None,
        string? Fingerprint = null)
    {
        public RunResult Decoded() =>
            (Output?.Result(ExitCode, End, Checkpoint) ?? new RunResult(ExitCode, "", "", End, OutputCut: false, Checkpoint)) with { Fingerprint = Fingerprint };

        public RawRunResult Raw() =>
            Output?.Raw(ExitCode, End, Checkpoint) ?? new RawRunResult(ExitCode, ReadOnlyMemory<byte>.Empty, "", End, OutputCut: false, Checkpoint);
    }

    /// <param name="untilBudget">The request's budget (and the core's cancellation): nothing has started yet.</param>
    /// <param name="untilDeadline">The budget plus the backstop (and the core's cancellation): the command may be running.</param>
    /// <param name="sink">When given, stdout goes there as it is read instead of being kept, and stderr is discarded.</param>
    private async Task<Ended> ExecAsync(RunSpec spec, string id, TimeSpan left, CancellationToken ct,
        CancellationToken untilBudget, CancellationToken untilDeadline, StdoutSink? sink = null)
    {
        List<string> argv = ["/bin/sh", "-c", Wrapper, Seconds(left), .. spec.Argv];
        // No Env here: an exec gets the container's environment, which the seal fixes to exactly the profile's variables.
        ContainerExecCreateResponse exec;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                exec = await docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
                {
                    AttachStdin = true,
                    AttachStdout = true,
                    AttachStderr = true,
                    // As 10001 in every profile, so the agent holds no capability until it runs sudo; never a tty, where
                    // sudo's use_pty would move the command out of the wrapper's process group and the group kill would miss it.
                    User = SealFlags.User,
                    TTY = false,
                    WorkingDir = SealFlags.WorkspacePath,
                    Cmd = argv,
                }, untilBudget);
                break;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return NotStarted();   // a created exec that was never started runs nothing
            }
            catch (DockerApiException) when (attempt == 0 && Containers.Persists(spec.Workspace))
            {
                // A kept machine that is not running (it stopped as it woke, its command unable to start, or since) is replaced
                // once, and the command runs in the new one. Anything else, or a second failure, is the error it was.
                string? replacement;
                try
                {
                    replacement = await Containers.HealAsync(spec.Workspace, id, untilBudget);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return NotStarted();
                }
                if (replacement is null) throw;
                id = replacement;
            }
        }

        var started = time.GetTimestamp();
        MultiplexedStream startedStream;
        try
        {
            startedStream = await docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters(), untilDeadline);
        }
        catch (OperationCanceledException)
        {
            // The engine may have started the command without answering; with no process group to kill, only removing
            // the container is sure to end it, and that is done only when no other command runs in it.
            log.LogWarning("Starting a command in {Workspace} got no answer", spec.Workspace);
            await Containers.RemoveIfAloneAsync(spec.Workspace, id);
            if (ct.IsCancellationRequested) throw new OperationCanceledException("The request was abandoned.", ct);
            return new Ended(null, -1, RunEnd.Unanswered);
        }
        using var stream = startedStream;
        var output = new CapturedOutput(spec.MaxOutputBytes, sink);
        var pumping = PumpAsync(stream, output);
        _ = FeedAsync(stream, spec.Stdin);

        try
        {
            await pumping.WaitAsync(untilDeadline);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await AbandonAsync(spec.Workspace, id, output, pumping, stream);
            throw new OperationCanceledException("The request was abandoned.", ct);
        }
        catch (OperationCanceledException)
        {
            log.LogWarning("A command in {Workspace} outlived its timeout", spec.Workspace);
            await KillGroupAsync(spec.Workspace, id, output);
            await Containers.RemoveIfAloneAsync(spec.Workspace, id);
            await SettleAsync(pumping, stream);
            return new Ended(output, KilledExit, RunEnd.TimedOut);
        }

        var ran = time.GetElapsedTime(started);
        var exit = await ExitCodeAsync(exec.ID);
        // No exit code: the exec is gone with its container (removed, reaped, the engine restarted under it), or the engine
        // stopped answering, or still called it running after every poll.
        if (exit is null) return new Ended(output, -1, RunEnd.Lost);
        // Decided by the clock: a command the memory limit killed also ends 137, and one may exit 124 by itself.
        var timedOut = ran >= left && exit is TimeoutExit or KilledExit;
        // The exec ends when the command does, but its children may not have: one that ignored TERM is still running.
        // When they cannot be killed (no room to start the killer, or it failed), only removing the container ends them,
        // and that is done only when no other command runs in it.
        if (timedOut && !await KillGroupAsync(spec.Workspace, id, output, afterGrace: true))
            await Containers.RemoveIfAloneAsync(spec.Workspace, id);
        if (timedOut) return new Ended(output, exit.Value, RunEnd.TimedOut);
        if (exit is not KilledExit) return new Ended(output, exit.Value, RunEnd.Exited);
        await delays.AfterKilledExitAsync();
        // Removing the container KILLs the command too, and the engine may answer for the exec before it drops it with
        // its container: a 137 from a container that is gone, or no longer running, is not the command's own.
        if (await ContainerGoneAsync(spec.Workspace, id, ct)) return new Ended(output, -1, RunEnd.Lost);
        return new Ended(output, exit.Value, await KilledForMemoryAsync(spec.Workspace, id, output, ct) ? RunEnd.OutOfMemory : RunEnd.Exited);
    }

    /// <summary>
    /// Whether the engine says the container is gone or no longer running. False when it cannot say in time: a run is
    /// never said to be lost without that evidence. An engine error is asked again: Podman 5.7 answers 500 ("no such
    /// container") for a container in the middle of its removal, and 404 once it is done.
    /// </summary>
    private async Task<bool> ContainerGoneAsync(string workspace, string id, CancellationToken ct)
    {
        using var grace = new CancellationTokenSource(ExitCodeWait, time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, grace.Token);
        try
        {
            while (true)
            {
                try
                {
                    var inspect = await docker.Containers.InspectContainerAsync(id, bound.Token);
                    return inspect.State is { Running: false };
                }
                catch (DockerContainerNotFoundException)
                {
                    return true;
                }
                catch (DockerApiException)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), time, bound.Token);
                }
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Could not inspect the container of {Workspace}: {ExceptionType}", workspace, e.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Whether the memory limit killed anything in the container while this command ran: its count of memory kills is now
    /// higher than the wrapper read at the start. False whenever either count is unknown: a kill is never said to be for
    /// memory without that evidence. The count is the container's, not the command's: when another command in the
    /// workspace is killed for memory while this one exits 137 by itself, this one is said to be out of memory too.
    /// </summary>
    private async Task<bool> KilledForMemoryAsync(string workspace, string id, CapturedOutput output, CancellationToken ct)
    {
        if (output.MemoryKillsBefore is not { } before) return false;
        try
        {
            using var grace = new CancellationTokenSource(AbandonGrace, time);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, grace.Token);
            var after = await MemoryKillsAsync(id, bound.Token).WaitAsync(bound.Token);
            return after > before;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Could not read the memory kills in {Workspace}: {ExceptionType}", workspace, e.GetType().Name);
            return false;
        }
    }

    /// <summary>The container's count of memory kills, read by an exec of cat (one process, no forks); null when it isn't there.</summary>
    private async Task<long?> MemoryKillsAsync(string id, CancellationToken bound)
    {
        var read = await docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = SealFlags.User,
            TTY = false,
            Cmd = ["/bin/cat", MemoryEvents],
        }, bound);
        using var stream = await docker.Exec.StartContainerExecAsync(read.ID, new ContainerExecStartParameters(), bound);
        var (stdout, _) = await stream.ReadOutputToEndAsync(bound);
        return OomKills(stdout);
    }

    /// <summary>The <c>oom_kill</c> count in the text of a memory.events file, or null when it has none.</summary>
    internal static long? OomKills(string memoryEvents)
    {
        foreach (var line in memoryEvents.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts is ["oom_kill", var count] && long.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return value;
        }
        return null;
    }

    /// <summary>
    /// Kills the command's process group; if that does not end it within the grace, removes the container, but only
    /// when no other command runs in it.
    /// </summary>
    private async Task AbandonAsync(string workspace, string id, CapturedOutput output, Task pumping, MultiplexedStream stream)
    {
        var grace = Task.Delay(AbandonGrace, time);
        await KillGroupAsync(workspace, id, output);
        if (await Task.WhenAny(pumping, grace) == pumping)
        {
            log.LogInformation("Stopped an abandoned command in {Workspace}", workspace);
            return;
        }
        log.LogWarning("An abandoned command in {Workspace} did not stop", workspace);
        await Containers.RemoveIfAloneAsync(workspace, id);
        await SettleAsync(pumping, stream);
    }

    /// <summary>
    /// Kills this command's process group, when it is known: at once, or <paramref name="afterGrace"/> as
    /// <see cref="GroupKiller"/> does. Only that group: never another command in the workspace. Never throws, and never
    /// takes longer than the abandon grace (and the exit-code wait after it).
    /// </summary>
    /// <returns>
    /// False when the group is unknown, or the killer could not start or (after the grace) did not exit 0; otherwise true.
    /// </returns>
    private async Task<bool> KillGroupAsync(string workspace, string id, CapturedOutput output, bool afterGrace = false)
    {
        if (output.ProcessGroup is not { } group) return false;
        string killer;
        try
        {
            using var bound = new CancellationTokenSource(AbandonGrace, time);
            killer = await KillGroupAsync(workspace, id, group, afterGrace, bound.Token).WaitAsync(bound.Token);
        }
        catch (Exception e)
        {
            log.LogWarning("Could not kill a command's process group in {Workspace}: {ExceptionType}", workspace, e.GetType().Name);
            return false;
        }
        // An immediate kill's callers have their own fallback, and its exit code says only whether anything was left.
        if (!afterGrace || await ExitCodeAsync(killer) is 0) return true;
        log.LogWarning("Killing a command's process group in {Workspace} failed", workspace);
        return false;
    }

    /// <summary>
    /// Runs the killer as <see cref="SealFlags.KillerUser"/>: in a private workspace root with <c>KILL</c>, the one user that
    /// can signal both the agent's processes and those it started through <c>sudo</c> (a 10001 killer's <c>kill -0</c> reads
    /// a group of root processes as gone; root without <c>KILL</c> cannot signal 10001's). Its text is fixed; the group id is
    /// its only argument.
    /// </summary>
    /// <returns>The killer exec's id, once it has ended.</returns>
    private async Task<string> KillGroupAsync(string workspace, string id, int group, bool afterGrace, CancellationToken bound)
    {
        var pgid = group.ToString(CultureInfo.InvariantCulture);
        var kill = await docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = SealFlags.KillerUser(workspace),
            TTY = false,
            Cmd = afterGrace ? ["/bin/bash", "-c", GroupKiller, pgid] : ["/usr/bin/kill", "-KILL", "--", "-" + pgid],
        }, bound);
        using var stream = await docker.Exec.StartContainerExecAsync(kill.ID, new ContainerExecStartParameters(), bound);
        await stream.ReadOutputToEndAsync(bound);
        return kill.ID;
    }

    /// <summary>The exec's exit code once the engine has recorded it; null when the exec is gone (its container was removed).</summary>
    private async Task<int?> ExitCodeAsync(string execId)
    {
        using var bound = new CancellationTokenSource(ExitCodeWait, time);
        for (var attempt = 0; attempt < 40; attempt++)
        {
            ContainerExecInspectResponse inspect;
            try
            {
                inspect = await docker.Exec.InspectContainerExecAsync(execId, bound.Token);
            }
            catch (DockerApiException)
            {
                return null;
            }
            catch (OperationCanceledException)
            {
                return null;   // the engine has stopped answering: the exit code is unknown
            }
            if (!inspect.Running) return inspect.ExitCode is { } code ? (int)code : null;
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), time, bound.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>Reads both streams to the end. Never throws: a broken stream is the end of the output.</summary>
    private static async Task PumpAsync(MultiplexedStream stream, CapturedOutput output)
    {
        var buffer = new byte[81920];
        try
        {
            while (true)
            {
                var read = await stream.ReadOutputAsync(buffer, 0, buffer.Length, CancellationToken.None);
                if (read.EOF) return;
                await output.AddAsync(read.Target, buffer.AsMemory(0, read.Count));
            }
        }
        catch (Exception)
        {
            // The stream was closed under us (container removed, stream disposed), or the engine's stream broke: for a
            // kept output, what was read is the output; a streamed one is told it was not whole.
            output.ReadFailed();
        }
    }

    /// <summary>Writes stdin and closes it, so the command sees its end. A command that never reads it does not hold the run.</summary>
    private static async Task FeedAsync(MultiplexedStream stream, string? stdin)
    {
        try
        {
            if (!string.IsNullOrEmpty(stdin))
            {
                var bytes = Encoding.UTF8.GetBytes(stdin);
                await stream.WriteAsync(bytes, 0, bytes.Length, CancellationToken.None);
            }
            stream.CloseWrite();
        }
        catch (Exception)
        {
            // The command ended without reading all of it.
        }
    }

    /// <summary>
    /// Gives the reader a moment to see the end of a stream whose container was just removed; if it does not, closes
    /// the stream under it. Either way the reader has stopped when this returns, so the output can be read.
    /// </summary>
    private async Task SettleAsync(Task pumping, MultiplexedStream stream)
    {
        try
        {
            await pumping.WaitAsync(AbandonGrace, time);
        }
        catch (TimeoutException)
        {
            stream.Dispose();
            await pumping;
        }
    }

    private static string Seconds(TimeSpan left) =>
        Math.Round(left.TotalSeconds, 3, MidpointRounding.ToZero).ToString("0.###", CultureInfo.InvariantCulture) + "s";

    /// <summary>
    /// Where a streamed run's stdout goes, one piece at a time. A piece is handed on only once the one before it was taken.
    /// The first failure stops the handing on (the rest is drained and dropped, so the command never blocks on the pipe)
    /// and cancels <paramref name="broken"/>, which ends the command. Never throws.
    /// </summary>
    private sealed class StdoutSink(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout, CancellationTokenSource broken)
    {
        private long _bytes;
        private volatile bool _broken;

        private volatile bool _readFailed;

        /// <summary>The bytes the receiver took.</summary>
        public long Bytes => Interlocked.Read(ref _bytes);
        public bool Broken => _broken;
        /// <summary>Reading the engine's stream threw, so it ended before the command's output did.</summary>
        public bool ReadFailed => _readFailed;

        public void MarkReadFailed() => _readFailed = true;

        /// <summary>The memory is the reader's buffer: it is valid only until this returns.</summary>
        public async ValueTask SendAsync(ReadOnlyMemory<byte> data)
        {
            if (_broken || data.IsEmpty) return;
            try
            {
                await onStdout(data, broken.Token);
                Interlocked.Add(ref _bytes, data.Length);
            }
            catch (Exception)
            {
                _broken = true;
                try
                {
                    broken.Cancel();
                }
                catch (Exception)
                {
                    // A callback on the token failed; the token is cancelled all the same.
                }
            }
        }
    }

    /// <summary>
    /// Both output streams, each kept up to its cap and drained past it (so the command never blocks on a full pipe).
    /// The first line of stdout is the process group id and the count of memory kills the wrapper prints; it is read off
    /// before any output is kept. Stderr is kept up to the same cap, but never more than <see cref="MaxStderr"/>: an
    /// export's cap is far larger than any complaint it may print. With a <paramref name="sink"/>, stdout after that line
    /// goes to it instead of being kept, and stderr is dropped.
    /// </summary>
    private sealed class CapturedOutput(int max, StdoutSink? sink = null)
    {
        private const int MaxGroupLine = 32;
        /// <summary>Above every cap but an export's (a read's is 1,000,022 bytes), so no other run keeps less stderr than before.</summary>
        private const int MaxStderr = 1_048_576;
        private readonly int _maxStderr = Math.Min(max, MaxStderr);
        private readonly MemoryStream _stdout = new();
        private readonly MemoryStream _stderr = new();
        private readonly List<byte> _groupLine = [];
        private bool _groupRead;
        private bool _stdoutCut, _stderrCut;
        private volatile object? _group;
        private volatile object? _memoryKills;

        public int? ProcessGroup => _group as int?;
        /// <summary>The container's count of memory kills when the command started, or null when the wrapper could not read it.</summary>
        public long? MemoryKillsBefore => _memoryKills as long?;

        public async ValueTask AddAsync(MultiplexedStream.TargetStream target, ReadOnlyMemory<byte> data)
        {
            if (target == MultiplexedStream.TargetStream.StandardError)
            {
                if (sink is null) Keep(_stderr, ref _stderrCut, data.Span, _maxStderr);
                return;
            }
            if (!_groupRead)
            {
                var newline = data.Span.IndexOf((byte)'\n');
                var part = newline < 0 ? data : data[..newline];
                if (_groupLine.Count + part.Length > MaxGroupLine)
                {
                    // Not the wrapper's line: keep it all as output, with no group to kill.
                    _groupRead = true;
                    await StdoutAsync(_groupLine.ToArray());
                    await StdoutAsync(data);
                    return;
                }
                _groupLine.AddRange(part.Span);
                if (newline < 0) return;
                _groupRead = true;
                ReadGroupLine(Encoding.ASCII.GetString([.. _groupLine]));
                data = data[(newline + 1)..];
            }
            await StdoutAsync(data);
        }

        /// <summary>The reader stopped on an exception, not at the end of the stream.</summary>
        public void ReadFailed() => sink?.MarkReadFailed();

        private ValueTask StdoutAsync(ReadOnlyMemory<byte> data)
        {
            if (sink is not null) return sink.SendAsync(data);
            Keep(_stdout, ref _stdoutCut, data.Span, max);
            return ValueTask.CompletedTask;
        }

        /// <summary>The wrapper's line: the group id, a space, and the count of memory kills (empty when unread).</summary>
        private void ReadGroupLine(string line)
        {
            var space = line.IndexOf(' ');
            var group = space < 0 ? line : line[..space];
            if (int.TryParse(group, NumberStyles.None, CultureInfo.InvariantCulture, out var pgid) && pgid > 1) _group = pgid;
            if (space >= 0 && long.TryParse(line[(space + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var kills))
                _memoryKills = kills;
        }

        private static void Keep(MemoryStream into, ref bool cut, ReadOnlySpan<byte> data, int cap)
        {
            var room = cap - (int)into.Length;
            if (data.Length > room) cut = true;
            if (room > 0) into.Write(data[..Math.Min(room, data.Length)]);
        }

        public RunResult Result(int exitCode, RunEnd end, CheckpointState checkpoint) => new(
            exitCode,
            OutputText.Decode(_stdout.GetBuffer().AsSpan(0, (int)_stdout.Length), _stdoutCut),
            Stderr(),
            end,
            _stdoutCut || _stderrCut,
            checkpoint);

        /// <summary>Stdout as the bytes kept, without a copy: call it only once the reader has stopped.</summary>
        public RawRunResult Raw(int exitCode, RunEnd end, CheckpointState checkpoint) => new(
            exitCode,
            _stdout.GetBuffer().AsMemory(0, (int)_stdout.Length),
            Stderr(),
            end,
            _stdoutCut || _stderrCut,
            checkpoint);

        private string Stderr() => OutputText.Decode(_stderr.GetBuffer().AsSpan(0, (int)_stderr.Length), _stderrCut);
    }
}
