using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Containers;

/// <summary>
/// The machine lifecycle on rootless Podman, through its Docker-compatible API: one container per workspace, named from the key alone
/// (<see cref="SandboxNames.Container"/>), with the key's own volume (and, but for a scratch key, its own network socket's folder) as
/// its mounts. It decides nothing: <see cref="WorkspaceMachines"/> holds the locks, admission, idle policy and the start pass, and
/// calls this in the order it needs. Every engine call is one the host's decision asked for, in that order. Its workspaces are volumes
/// (<see cref="ContainerWorkspaceStore"/>), its network sockets are placed for Podman's binds (<see cref="ContainerEgressPlacement"/>),
/// and an exec is the engine's (<see cref="PodmanPendingExec"/>).
/// </summary>
sealed class PodmanBackend(IDockerClient docker, SandboxSettings settings, SealFlags seal, ContainerEgressPlacement egress, IRunnerDelays delays,
    TimeProvider time, ILogger log) : IMachineBackend
{
    /// <summary>
    /// A removal's, a stop's and a grant's own bound. Removal is cleanup that must happen even when the request that needed it was
    /// cancelled, so it does not take the request's token; it gets this fixed time instead, and gives up (logged) when the engine
    /// does not answer. The same as <see cref="WorkspaceMachines.RemoveTimeout"/>.
    /// </summary>
    public static readonly TimeSpan RemoveTimeout = TimeSpan.FromSeconds(10);

    public const string ImageChanged = "The sandbox's runtime image changed while the workspace's container was being made, so nothing was run.";

    /// <summary>The image label the runtime image's forwarder comes with (<c>deploy/sandbox-runtime.Dockerfile</c>).</summary>
    public const string ForwarderLabel = "meshstead.egress-forwarder";

    public static string NoForwarder(string image) => $"The runtime image {image} has no network forwarder. Rebuild it as the sandbox user (see the README).";

    /// <summary>The image label of a runtime image that can run containers inside a machine (<c>deploy/sandbox-runtime.Dockerfile</c>).</summary>
    public const string ContainersLabel = "meshstead.containers";

    /// <summary>
    /// The container's own cgroup v2 memory events, as a process inside it sees them (the engine gives each container its
    /// own cgroup namespace). Its <c>oom_kill</c> line counts the processes the memory limit has killed in the container.
    /// </summary>
    public const string MemoryEvents = "/sys/fs/cgroup/memory.events";

    /// <summary>How long a stopped machine's processes get to end on TERM before the engine KILLs them.</summary>
    private const int StopWaitSeconds = 5;

    /// <summary>How long the engine has to say whether a container is gone (<see cref="IsGoneAsync"/>).</summary>
    private static readonly TimeSpan GoneWait = TimeSpan.FromSeconds(5);

    private readonly ContainerWorkspaceStore _store = new(docker, settings, new HelperFlags(settings, seal), time, log);

    public string Name => "containers";

    public string MemoryEventsPath => MemoryEvents;

    public long ReserveBytes => seal.MemoryBytes;

    public IWorkspaceStore Workspaces => _store;

    public IEgressPlacement Egress => egress;

    /// <summary>
    /// The configured image, when it is there: its warnings (<see cref="ImageWarnings"/>), and whether a room's or a person's machine may
    /// have containers inside, which needs both the image's nested Podman (<see cref="ContainersLabel"/>) and system paths that are all
    /// root's, without which a room's machine keeps a read-only root and cannot store an image (the relaxed shape must never exist where
    /// it cannot work). An image the engine does not have is not present; any other failure to ask is thrown.
    /// </summary>
    public async Task<BackendStatus> StatusAsync(CancellationToken ct)
    {
        try
        {
            var image = await docker.Images.InspectImageAsync(settings.Image, ct);
            var containers = image.Config?.Labels is { } labels && labels.TryGetValue(ContainersLabel, out var value) && value == "1"
                && SealFlags.SystemPathsAreRoots(labels);
            return new BackendStatus(true, containers, ImageWarnings(settings.Image, image));
        }
        catch (DockerImageNotFoundException)
        {
            return new BackendStatus(false, false, []);
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return new BackendStatus(false, false, []);
        }
    }

    /// <summary>
    /// What <c>/status</c> says about the configured image, when it is there: that it has no forwarder (an image built before it), in
    /// which every shared or private workspace's container would end at once, its command missing.
    /// </summary>
    internal static IReadOnlyList<string> ImageWarnings(string image, ImageInspectResponse inspect) =>
        inspect.Config?.Labels is { } labels && labels.TryGetValue(ForwarderLabel, out var value) && value == "1" ? [] : [NoForwarder(image)];

    /// <summary>
    /// Makes the exec in the container: never a tty, where sudo's use_pty would move the command out of the wrapper's process group
    /// and the group kill would miss it. Its environment is the container's, which the seal fixes to exactly the profile's
    /// variables; <paramref name="extraEnvironment"/>, when given, is appended by the engine on this exec alone (a run's fixed
    /// Git-transport entries), and null asks for no <c>Env</c> on the exec at all, so a run without them is byte-for-byte the call
    /// it always was. The agent is <see cref="SealFlags.User"/> in every profile, so it holds no capability until it runs sudo;
    /// root is the container's own (<see cref="SealFlags.PrivateContainerUser"/>). A command has its stdin and the workspace folder; a
    /// service exec neither. An engine error (the container is not running, or gone: Podman 5.7 answers 500 for a stopped one) is
    /// <see cref="MachineExecRefusedException"/>, carrying it.
    /// </summary>
    public async Task<IPendingExec> PrepareExecAsync(string id, ExecUser user, IReadOnlyList<string> argv, ExecKind kind, CancellationToken budget,
        IReadOnlyList<string>? extraEnvironment)
    {
        var parameters = kind == ExecKind.Command
            ? new ContainerExecCreateParameters
            {
                AttachStdin = true,
                AttachStdout = true,
                AttachStderr = true,
                User = UserOf(user),
                TTY = false,
                WorkingDir = SealFlags.WorkspacePath,
                Cmd = [.. argv],
                Env = extraEnvironment is { } env ? [.. env] : null!,
            }
            : new ContainerExecCreateParameters
            {
                AttachStdout = true,
                AttachStderr = true,
                User = UserOf(user),
                TTY = false,
                Cmd = [.. argv],
            };
        ContainerExecCreateResponse exec;
        try
        {
            exec = await docker.Exec.CreateContainerExecAsync(id, parameters, budget);
        }
        catch (DockerApiException e)
        {
            throw new MachineExecRefusedException("The machine refused the command.", e);
        }
        return new PodmanPendingExec(docker, exec.ID, time);
    }

    private static string UserOf(ExecUser user) => user == ExecUser.Root ? SealFlags.PrivateContainerUser : SealFlags.User;

    /// <summary>A container as the engine listed or inspected it, with what the engine said, for a later comparison.</summary>
    private sealed record ContainerLook(string Id, string? Key, MachineState State, bool? Containers, long ReservedBytes, bool IsMachine,
        ContainerInspectResponse? Inspect) : MachineLook(Id, Key, State, Containers, ReservedBytes, IsMachine);

    public IDecision Begin(bool pass) => pass ? ImageOfThisPass() : ImageOfThisCommand();

    /// <summary>Every container, in any state, labelled with this prefix as its owner, in the engine's order.</summary>
    public async Task<IReadOnlyList<MachineLook>> ListAsync(CancellationToken ct)
    {
        var all = await docker.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool> { [$"{SealFlags.OwnerLabel}={settings.Prefix}"] = true },
            },
        }, ct);
        // Checked again here: the filter is the engine's, and the owner must match exactly.
        return all.Where(c => Label(c, SealFlags.OwnerLabel, settings.Prefix)).Select(Listed).ToList();
    }

    /// <summary>
    /// A listed container: its key when its workspace label is a valid key (whatever its role), and whether it is a workspace's machine
    /// rather than a helper. The list's state names: <c>running</c>, <c>exited</c> (stopped), and anything else (created only, among others).
    /// </summary>
    private static ContainerLook Listed(ContainerListResponse c) => new(
        c.ID,
        c.Labels.TryGetValue(SealFlags.WorkspaceLabel, out var key) && WorkspaceKey.IsValid(key) ? key : null,
        c.State switch { "running" => MachineState.Running, "exited" => MachineState.Stopped, _ => MachineState.Created },
        null,
        0,
        Label(c, SealFlags.RoleLabel, SealFlags.WorkspaceRole),
        null);

    public async Task<MachineLook?> LookAsync(string key, CancellationToken ct) =>
        Inspected(await InspectAsync(SandboxNames.Container(settings.Prefix, key), ct));

    public async Task<MachineLook?> LookAgainAsync(MachineLook listed, CancellationToken ct) => Inspected(await InspectAsync(listed.Id, ct));

    /// <summary>
    /// An inspected container: running as the engine says it (<c>State.Running</c>), the flag it was made with
    /// (<see cref="SealFlags.ContainersOf"/>), and the memory it holds (its own limit, else the seal's).
    /// </summary>
    private ContainerLook? Inspected(ContainerInspectResponse? inspect) => inspect is null ? null : new(
        inspect.ID,
        inspect.Config?.Labels is { } labels && labels.TryGetValue(SealFlags.WorkspaceLabel, out var key) && WorkspaceKey.IsValid(key) ? key : null,
        inspect.State?.Running == true ? MachineState.Running : inspect.State?.Status == "exited" ? MachineState.Stopped : MachineState.Created,
        SealFlags.ContainersOf(inspect),
        inspect.HostConfig?.Memory ?? seal.MemoryBytes,
        inspect.Config?.Labels is { } roles && roles.TryGetValue(SealFlags.RoleLabel, out var role) && role == SealFlags.WorkspaceRole,
        inspect);

    /// <summary>
    /// For a kept machine (<see cref="KeptDifferenceAsync"/>): the seal's first difference or an image id other than the current one.
    /// For any other: the seal's first difference, held to what its own image says about its system paths.
    /// </summary>
    public async Task<string?> DifferenceAsync(MachineLook machine, MachineWant want, IDecision decision, CancellationToken ct)
    {
        var inspect = (machine as ContainerLook)?.Inspect ?? throw new ArgumentException("Only an inspected container can be compared.", nameof(machine));
        return want.Kept
            ? await KeptDifferenceAsync(inspect, want.Key, want.Containers, Image(decision), ct)
            : seal.Difference(inspect, want.Key, want.Containers, SealFlags.SystemPathsAreRoots(inspect.Config?.Labels));
    }

    /// <summary>
    /// What makes a kept machine unfit to start again: the seal's first difference (<see cref="SealFlags.Difference"/>), or an image
    /// id other than the one the configured image name names now (a rebuild or a retag). Null when it may be started.
    /// </summary>
    /// <remarks>
    /// The seal is held to what the container's OWN image says about its system paths (<see cref="SealFlags.SystemPathsLabel"/>; Podman
    /// lists an image's labels among its container's, which a row pins): that is what decides whether its writable root is safe, since
    /// a container keeps its own image's layers whatever the tag names now. The image id check then replaces a machine whose image is
    /// no longer the current one. So a pass that cannot read the image never removes a machine for a label it could not read.
    /// </remarks>
    private async Task<string?> KeptDifferenceAsync(ContainerInspectResponse inspect, string key, bool containers, CurrentImage image, CancellationToken ct)
    {
        var current = await image.GetAsync(ct);
        var systemPathsRoot = SealFlags.SystemPathsAreRoots(inspect.Config?.Labels);
        return seal.Difference(inspect, key, containers, systemPathsRoot) ?? (current is null ? null : SealFlags.ImageIdDifference(inspect, current.ID));
    }

    /// <summary>
    /// Makes and starts the key's container: from the image the decision says (one that the engine then reports made from another
    /// image id, retagged in between, is removed and the command fails: its flags followed the labels of the image it was asked about),
    /// its volume, the host's socket (<paramref name="beforeMachine"/>), then the container. Started, a person's own is given its two
    /// folders (<see cref="GrantAgentDirsAsync"/>) before any command can run. A failure after the container is made removes it.
    /// </summary>
    public async Task<string> CreateAsync(MachineWant want, IDecision decision, Func<Task> beforeMachine, CancellationToken ct)
    {
        var workspace = want.Key;
        var current = await Image(decision).RequiredAsync(ct);
        var systemPathsRoot = SealFlags.SystemPathsAreRoots(current.Config?.Labels);
        await _store.EnsureVolumeAsync(SandboxNames.WorkspaceVolume(settings.Prefix, workspace), workspace, ct);
        // The socket first: the container binds its folder, which must be the one the service listens in.
        await beforeMachine();
        // The one call that makes a workspace's container: through the profile file, with the seal's own flags for the key, built in
        // the call itself (SealLayoutTests.only_the_profile_file_creates_containers pins it here). The image's PATH is read here, so an
        // image without one throws before anything is made.
        var created = await seal.Profile.CreateContainerAsync(docker, seal.For(workspace, PathOf(current), want.Containers, systemPathsRoot), ct);
        try
        {
            if (await InspectAsync(created.ID, ct) is not { } made || SealFlags.ImageIdDifference(made, current.ID) is not null)
            {
                log.LogWarning("The container for {Workspace} was made from another image than the one asked about; removing it", workspace);
                throw new InvalidOperationException(ImageChanged);
            }
            await docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters(), ct);
            await delays.AfterContainerStartAsync();
        }
        catch
        {
            // Known gap (pre-existing, unchanged): when this removal times out or throws, the create still throws with a machine that
            // may be running, the host releases its memory, and the socket made before it stays open, so the next command can use
            // that machine with no memory reserved. The seam's contract (throw only once confirmed not running) is not met here.
            await RemoveAsync(created.ID);
            throw;
        }
        // Never throws (its own bound, every failure logged), so nothing after the start can leave a running container whose
        // memory is released: a command given up on during it still leaves the machine reserved and its folders given.
        await GrantAgentDirsAsync(workspace, created.ID, want.Containers, systemPathsRoot);
        log.LogInformation("Started the container for {Workspace}", workspace);
        return created.ID;
    }

    /// <summary>
    /// Starts a kept machine that matches. Its image id is the current one (it matched), so the current image's label is its own;
    /// read before the start, so nothing that reads it can be taken for a machine that cannot start. A start that throws, or a
    /// machine not running once it has, is <see cref="MachineCannotStartException"/>.
    /// </summary>
    public async Task StartAsync(string id, MachineWant want, IDecision decision, CancellationToken ct)
    {
        var workspace = want.Key;
        var systemPathsRoot = SealFlags.SystemPathsAreRoots((await Image(decision).RequiredAsync(ct)).Config?.Labels);
        try
        {
            await docker.Containers.StartContainerAsync(id, new ContainerStartParameters(), ct);
            if (await InspectAsync(id, ct) is { State.Running: true })
            {
                await GrantAgentDirsAsync(workspace, id, want.Containers, systemPathsRoot);
                return;
            }
            log.LogWarning("The machine for {Workspace} stopped as it started; replacing it", workspace);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("The machine for {Workspace} could not start ({ExceptionType}); replacing it", workspace, e.GetType().Name);
            throw new MachineCannotStartException("The machine could not start.", e);
        }
        throw new MachineCannotStartException("The machine stopped as it started.");
    }

    /// <summary>
    /// Stops the container, giving its processes <see cref="StopWaitSeconds"/> to end on TERM, within <see cref="RemoveTimeout"/>;
    /// then asks the engine. True only when inspect confirms it is not running (or the engine has no such container); a stop the
    /// engine refuses or does not answer is logged, and then the inspect decides.
    /// </summary>
    public async Task<bool> StopConfirmedAsync(string id, string key)
    {
        using (var bound = new CancellationTokenSource(RemoveTimeout, time))
        {
            try
            {
                await docker.Containers.StopContainerAsync(id, new ContainerStopParameters { WaitBeforeKillSeconds = StopWaitSeconds }, bound.Token);
            }
            catch (DockerContainerNotFoundException)
            {
                return true;
            }
            catch (Exception e)
            {
                log.LogWarning("Stopping the machine for {Workspace} failed: {ExceptionType}", key, e.GetType().Name);
            }
        }
        using var look = new CancellationTokenSource(RemoveTimeout, time);
        try
        {
            var inspect = await docker.Containers.InspectContainerAsync(id, look.Token);
            if (inspect.State is { Running: false, Paused: false, Restarting: false } && inspect.State.Status != "stopping") return true;
            log.LogWarning("The machine for {Workspace} is still running after its stop", key);
            return false;
        }
        catch (DockerContainerNotFoundException)
        {
            return true;
        }
        catch (Exception e)
        {
            log.LogWarning("Could not tell whether the machine for {Workspace} stopped: {ExceptionType}", key, e.GetType().Name);
            return false;
        }
    }

    Task<bool> IMachineBackend.RemoveAsync(string id, string? key) => RemoveAsync(id);

    /// <summary>
    /// Removes the container, ending whatever runs in it. The volume stays. Never takes longer than <see cref="RemoveTimeout"/>.
    /// A request the idle engine drops as it exits (<see cref="HttpRequestException"/>) is retried once; one dropped on both tries
    /// propagates, as it did before the retry.
    /// </summary>
    /// <returns>True when the container is gone (removed, retried into a not-found, or already not there); false when the engine did not answer in time.</returns>
    public Task<bool> RemoveAsync(string id) => RemoveContainerAsync(docker, time, log, id);

    /// <summary>See <see cref="RemoveAsync(string)"/>: a workspace's container or a checkpoint helper (<see cref="ContainerWorkspaceStore"/>).</summary>
    internal static async Task<bool> RemoveContainerAsync(IDockerClient docker, TimeProvider time, ILogger log, string id)
    {
        using var bound = new CancellationTokenSource(RemoveTimeout, time);
        try
        {
            // A request the idle engine drops as it exits is asked once more (a transport error says nothing about the container);
            // a not-found on the retry is the removal it already did.
            await EngineRetry.Once(() => docker.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true }, bound.Token));
            return true;
        }
        catch (DockerContainerNotFoundException)
        {
            return true;
        }
        catch (DockerApiException e)
        {
            // An engine may remove the container and then fail a clean-up step after it: Podman 5.7 on Ubuntu 26.04
            // answers 500 for the last container on its default network, whose rootless network process AppArmor will
            // not let it signal. What is promised here is that the container is gone, so ask the engine; only a
            // container it no longer has counts. Anything else is the error it was.
            if (!await GoneAsync(docker, id, bound.Token)) throw;
            log.LogWarning("The engine answered {StatusCode} to removing container {ContainerId}, which is gone", (int)e.StatusCode, id[..Math.Min(12, id.Length)]);
            return true;
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            log.LogWarning("The engine did not remove container {ContainerId} within {Seconds} s", id[..Math.Min(12, id.Length)], RemoveTimeout.TotalSeconds);
            return false;
        }
    }

    /// <summary>True only when the engine says it has no such container; false when it has one or cannot say in time.</summary>
    private static async Task<bool> GoneAsync(IDockerClient docker, string id, CancellationToken bound)
    {
        try
        {
            await docker.Containers.InspectContainerAsync(id, bound);
            return false;
        }
        catch (DockerContainerNotFoundException)
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the engine says the container is gone or no longer running, within <see cref="GoneWait"/>. An engine error is asked
    /// again: Podman 5.7 answers 500 ("no such container") for a container in the middle of its removal, and 404 once it is done. Throws
    /// when it cannot say in time (the caller logs it and says the run is not lost: never without that evidence).
    /// </summary>
    public async Task<bool> IsGoneAsync(string id, CancellationToken ct)
    {
        using var grace = new CancellationTokenSource(GoneWait, time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, grace.Token);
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

    /// <summary>
    /// Whether the engine's process list of the machine shows only its own init and forwarder (<see cref="IdleProcesses"/>). False when
    /// the list has no command column; throws when it cannot be had within <see cref="RemoveTimeout"/> (the caller logs it and keeps the
    /// machine awake: a machine is never put to sleep under a process it could not see).
    /// </summary>
    public async Task<bool> OnlyInfrastructureAsync(string id, CancellationToken ct)
    {
        using var bound = new CancellationTokenSource(RemoveTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        var top = await docker.Containers.ListProcessesAsync(id, new ContainerListProcessesParameters(), linked.Token);
        var column = IdleProcesses.CommandColumn(top.Titles ?? []);
        if (column < 0) return false;
        return (top.Processes ?? []).All(p => p.Count > column && IdleProcesses.IsInfrastructure(p[column]));
    }

    /// <summary>True when more than <paramref name="over"/> pids are in use, as the engine's one-shot stats say; false when the engine refuses.</summary>
    public async Task<bool> OutOfProcessIdsAsync(string id, long over, CancellationToken ct)
    {
        var stats = new LastStats();
        try
        {
            await docker.Containers.GetContainerStatsAsync(id, new ContainerStatsParameters { Stream = false, OneShot = true }, stats, ct);
        }
        catch (DockerApiException)
        {
            return false;
        }
        return stats.Value?.PidsStats?.Current is { } current && (long)current > over;
    }

    private sealed class LastStats : IProgress<ContainerStatsResponse>
    {
        public ContainerStatsResponse? Value { get; private set; }
        public void Report(ContainerStatsResponse value) => Value = value;
    }

    /// <summary>The writable layer's size of each key's container (<see cref="LayerBytesAsync"/>), by key.</summary>
    public async Task<IReadOnlyDictionary<string, long?>> DiskBytesAsync(IReadOnlyCollection<string> keys)
    {
        var byName = await LayerBytesAsync([.. keys.Select(k => SandboxNames.Container(settings.Prefix, k))]);
        var sizes = new Dictionary<string, long?>(StringComparer.Ordinal);
        foreach (var key in keys)
            if (byName.TryGetValue(SandboxNames.Container(settings.Prefix, key), out var layer)) sizes[key] = layer;
        return sizes;
    }

    /// <summary>
    /// The writable layer's size of each named container, from the engine (<c>ListContainers</c> with sizes, about 80 ms for a
    /// 2 GB layer on Podman 5.7), filtered to those names so the engine sizes no other container. A name the engine does not
    /// list, or a list that fails within <see cref="RemoveTimeout"/>, is left out. Podman's name filter matches a part of a name,
    /// so the names are matched exactly here too.
    /// </summary>
    private async Task<Dictionary<string, long?>> LayerBytesAsync(IReadOnlyCollection<string> names)
    {
        var sizes = new Dictionary<string, long?>(StringComparer.Ordinal);
        if (names.Count == 0) return sizes;
        using var bound = new CancellationTokenSource(RemoveTimeout, time);
        try
        {
            var listed = await docker.Containers.ListContainersAsync(new ContainersListParameters
            {
                All = true,
                Size = true,
                Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["label"] = new Dictionary<string, bool> { [$"{SealFlags.OwnerLabel}={settings.Prefix}"] = true },
                    ["name"] = names.ToDictionary(n => n, _ => true, StringComparer.Ordinal),
                },
            }, bound.Token);
            foreach (var c in listed)
                foreach (var name in c.Names ?? [])
                    if (names.Contains(name.TrimStart('/'))) sizes[name.TrimStart('/')] = c.SizeRw;
        }
        catch (Exception e)
        {
            log.LogWarning("Could not measure the machines' layers: {ExceptionType}", e.GetType().Name);
        }
        return sizes;
    }

    /// <summary>
    /// Gives a person's own agent the two folders <c>pip install</c> writes as typed (<see cref="SealFlags.AgentDirsCommand"/>, run as
    /// container root by its absolute path), right after its container starts (made or woken), under the key's lock, so no command
    /// runs before it. Only for a person's own workspace (by its profile, never by the container's user: a room may be made as root
    /// too) and only on an image whose system paths are root's (an older image gave them to the agent already). A failure is logged
    /// and the start goes on: nothing about the workspace's walls depends on it; without it the agent's own installs are refused.
    /// </summary>
    /// <remarks>
    /// It is bounded by its own <see cref="RemoveTimeout"/>, never by the command's token, as a removal or a stop is: it must happen
    /// whether or not the command that started the machine is still wanted. It holds the key's lock, and in a person's own workspace
    /// the agent (who has sudo) can make the script hang, so the whole exec is awaited as <c>WaitAsync(bound)</c>, as the killer and
    /// the memory read are: an engine call that does not honour its token cannot hold the lock past the bound. It never throws.
    /// </remarks>
    /// <returns>True when the folders were given or there were none to give; false when the grant failed (logged). The callers go on either way.</returns>
    private async Task<bool> GrantAgentDirsAsync(string workspace, string id, bool containers, bool systemPathsRoot)
    {
        if (!systemPathsRoot || !SealFlags.IsPrivate(SealFlags.ProfileOf(workspace, containers))) return true;
        using var bound = new CancellationTokenSource(RemoveTimeout, time);
        try
        {
            var exit = await GrantExitCodeAsync(id, bound.Token).WaitAsync(bound.Token);
            if (exit == 0) return true;
            if (exit is null) log.LogWarning("The agent's pip folders were not seen given in {Workspace}", workspace);
            else log.LogWarning("The agent's pip folders could not be given in {Workspace} (exit {ExitCode}); its installs there are refused", workspace, exit);
        }
        catch (Exception e)
        {
            log.LogWarning("The agent's pip folders could not be given in {Workspace}: {ExceptionType}", workspace, e.GetType().Name);
        }
        return false;
    }

    /// <summary>The grant's exec, run to its end: its exit code, or null when the engine still calls it running after a second.</summary>
    private async Task<long?> GrantExitCodeAsync(string id, CancellationToken bound)
    {
        var exec = await docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdout = true,
            AttachStderr = true,
            User = SealFlags.PrivateContainerUser,
            TTY = false,
            Cmd = [SealFlags.AgentDirsCommand],
        }, bound);
        using (var stream = await docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters(), bound))
            await stream.ReadOutputToEndAsync(bound);
        // The engine records the exit code just after the stream ends.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var ended = await docker.Exec.InspectContainerExecAsync(exec.ID, bound);
            if (!ended.Running) return ended.ExitCode;
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound);
        }
        return null;
    }

    private async Task<ContainerInspectResponse?> InspectAsync(string name, CancellationToken ct)
    {
        try
        {
            // A request the idle engine drops as it exits is asked once more: a transport error says nothing about the container.
            return await EngineRetry.Once(() => docker.Containers.InspectContainerAsync(name, ct));
        }
        catch (DockerContainerNotFoundException)
        {
            return null;
        }
    }

    private static bool Label(ContainerListResponse container, string name, string value) =>
        container.Labels is not null && container.Labels.TryGetValue(name, out var actual) && actual == value;

    /// <summary>The image's own <c>PATH=</c> entry, which the container's environment carries unchanged.</summary>
    private static string PathOf(ImageInspectResponse image) =>
        image.Config?.Env?.FirstOrDefault(e => e.StartsWith("PATH=", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("The sandbox image sets no PATH.");

    private static CurrentImage Image(IDecision decision) =>
        decision as CurrentImage ?? throw new ArgumentException("Not a decision of this backend's.", nameof(decision));

    /// <summary>
    /// The configured image as the engine reports it now (its id, its <c>PATH</c>, its labels), asked once per decision or pass. Null
    /// (a pass's only) when the engine cannot say: a pass then removes no machine for its image (a command's own check, which asks
    /// again, still replaces one).
    /// </summary>
    private sealed class CurrentImage(Func<CancellationToken, Task<ImageInspectResponse?>> ask) : IDecision
    {
        private Task<ImageInspectResponse?>? _image;

        public Task<ImageInspectResponse?> GetAsync(CancellationToken ct) => _image ??= ask(ct);

        /// <summary>For a command: the image, which <see cref="ImageOfThisCommand"/> never answers as null (a failure to ask throws).</summary>
        public async Task<ImageInspectResponse> RequiredAsync(CancellationToken ct) =>
            await GetAsync(ct) ?? throw new InvalidOperationException("The sandbox's runtime image could not be read.");
    }

    /// <summary>For a command: the image is asked of the engine now, and a failure to ask is the command's error.</summary>
    private CurrentImage ImageOfThisCommand() => new(async ct => await docker.Images.InspectImageAsync(settings.Image, ct));

    /// <summary>A new <see cref="CurrentImage"/> for one pass.</summary>
    private CurrentImage ImageOfThisPass() => new(async ct =>
    {
        try
        {
            return await docker.Images.InspectImageAsync(settings.Image, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Could not look at the image {Image}: {ExceptionType}", settings.Image, e.GetType().Name);
            return null;
        }
    });
}
