using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Container;

/// <summary>
/// Portable in-sandbox <see cref="ISandboxRunner"/> for environments without KVM (Windows/WSL2, Mac, ARM, non-KVM VPS):
/// each workspace is an isolated directory under <see cref="SandboxSettings.WorkspacesFolder"/> with clean child environments,
/// reflink/copy checkpoints (<c>cp -a --reflink=auto</c>), process-group timeouts, and a per-workspace loopback egress proxy
/// forwarding to <see cref="EgressSockets"/>.
/// </summary>
internal sealed class ContainerSandboxRunner(
    IOptions<SandboxSettings> options,
    EgressSockets egress,
    TimeProvider time,
    ILogger<ContainerSandboxRunner> log,
    BackendChoice? choice = null) : ISandboxRunner, IHostedService, IAsyncDisposable
{
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private const int TimeoutExit = 124;
    private const int KilledExit = 137;
    private const int PreviewGatewayPort = 8090;
    private static readonly TimeSpan MinimumCommandTime = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TcpConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RestoreCopyTimeout = TimeSpan.FromSeconds(75);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly bool HasSetsid = OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid");

    private static readonly string Version =
        typeof(ContainerSandboxRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    private readonly SandboxSettings _settings = options.Value;
    private readonly string _root = Path.GetFullPath(options.Value.WorkspacesFolder);
    private readonly ConcurrentDictionary<string, WorkspaceSlot> _slots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, byte> _proxyPorts = new();
    private readonly CancellationTokenSource _hostStopping = new();
    private int _disposed;

    private string WorkspacesRoot => Path.Join(_root, "w");
    private string CheckpointsRoot => Path.Join(_root, "c");

    private string WorkspaceDir(string key) => Path.Join(WorkspacesRoot, CheckedKey(key));
    private string CheckpointRoot(string key) => Path.Join(CheckpointsRoot, CheckedKey(key));
    private string CheckpointDir(string key, string id) => Path.Join(CheckpointRoot(key), CheckedCheckpoint(id));

    public Task StartAsync(CancellationToken ct)
    {
        EnsureDirectory(_root);
        EnsureDirectory(WorkspacesRoot);
        EnsureDirectory(CheckpointsRoot);
        SweepTempDirectories(WorkspacesRoot);
        SweepTempDirectories(CheckpointsRoot);
        log.LogInformation("In-sandbox container workspace runner started at {Root}", _root);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct) => await DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _hostStopping.CancelAsync(); } catch (ObjectDisposedException) { }
        foreach (var key in _slots.Keys.ToArray())
        {
            if (_slots.TryRemove(key, out var slot))
                await slot.DisposeAsync(_proxyPorts);
        }
        _hostStopping.Dispose();
    }

    public void SetMachineFlag(string workspace, bool? containers) { }

    public Task<SandboxStatus> StatusAsync(CancellationToken ct)
    {
        var machine = new MachineInfo(
            _settings.MemoryMb,
            _settings.TotalMemoryMb,
            _settings.DiskWarnMb * 1024L * 1024,
            ImageHasContainers: false,
            GuestCompose: false);
        var running = new RunningMachines(_slots.Count, 0);
        return Task.FromResult(new SandboxStatus(
            Version,
            ImagePresent: Directory.Exists(_root),
            Warnings: [],
            Protocol: SandboxProtocol.Current,
            Machine: machine,
            Isolation: choice?.Isolation ?? SandboxIsolation.Containers,
            IsolationReason: choice?.Reason ?? BackendSelection.ContainerChosen,
            Machines: running));
    }

    public async Task<RunResult> RunAsync(RunSpec spec, CancellationToken ct)
    {
        var (stdout, stderr, exitCode, end, cut, checkpoint) = await RunCoreAsync(spec, sink: null, ct);
        return new RunResult(
            exitCode,
            OutputText.Decode(stdout, cut),
            OutputText.Decode(stderr, cut),
            end,
            cut,
            checkpoint);
    }

    public async Task<RawRunResult> RunRawAsync(RunSpec spec, CancellationToken ct)
    {
        var (stdout, stderr, exitCode, end, cut, checkpoint) = await RunCoreAsync(spec, sink: null, ct);
        return new RawRunResult(
            exitCode,
            stdout,
            OutputText.Decode(stderr, cut),
            end,
            cut,
            checkpoint);
    }

    public async Task<StreamedRunEnd> RunStreamedAsync(RunSpec spec, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout, CancellationToken ct)
    {
        using var broken = CancellationTokenSource.CreateLinkedTokenSource(ct, _hostStopping.Token);
        var sink = new StreamSink(onStdout, broken);
        var (_, _, exitCode, end, _, _) = await RunCoreAsync(spec, sink, broken.Token);
        if (sink.Broken) throw new OperationCanceledException("The output could not be delivered.");
        return new StreamedRunEnd(exitCode, end, sink.Bytes);
    }

    private async Task<(byte[] Stdout, byte[] Stderr, int ExitCode, RunEnd End, bool OutputCut, CheckpointState Checkpoint)> RunCoreAsync(
        RunSpec spec, StreamSink? sink, CancellationToken ct)
    {
        var key = CheckedKey(spec.Workspace);
        var slot = GetSlot(key);
        var start = time.GetTimestamp();
        using var budget = new CancellationTokenSource(spec.Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token, _hostStopping.Token);
        var workspaceDir = WorkspaceDir(key);
        EnsureDirectory(workspaceDir);

        var checkpoint = spec.Checkpoint is null ? CheckpointState.None : CheckpointState.Failed;
        if (spec.Checkpoint is not null)
            checkpoint = await EnsureCheckpointAsync(slot, key, spec.Checkpoint, spec.Timeout - time.GetElapsedTime(start), linked.Token);

        LoopbackEgressProxy? proxy = null;
        if (MachineProfile.HasNetworkSocket(key))
            proxy = await EnsureProxyAsync(slot, key, linked.Token);

        var left = spec.Timeout - time.GetElapsedTime(start);
        if (spec.CommandLimit is { } limit && limit < left) left = limit;
        if (left < MinimumCommandTime || linked.IsCancellationRequested)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return ([], [], -1, RunEnd.NotStarted, false, checkpoint);
        }

        CancellationTokenSource runTokenSource;
        try
        {
            runTokenSource = slot.CreateRunTokenSource(linked.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ([], [], -1, RunEnd.NotStarted, false, checkpoint);
        }

        using (runTokenSource)
        using (var commandTimer = new CancellationTokenSource(left, time))
        using (var execLinked = CancellationTokenSource.CreateLinkedTokenSource(runTokenSource.Token, commandTimer.Token))
        {
            var psi = BuildStartInfo(workspaceDir, spec, proxy);
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("The command process could not start.");

            var counter = new OutputBudget(spec.MaxOutputBytes);
            var feedTask = FeedStdinAsync(process, spec.Stdin);
            var stdoutTask = sink is null
                ? ReadBufferedAsync(process.StandardOutput.BaseStream, counter)
                : StreamStdoutAsync(process.StandardOutput.BaseStream, sink);
            var stderrTask = sink is null
                ? ReadBufferedAsync(process.StandardError.BaseStream, counter)
                : DrainAsync(process.StandardError.BaseStream);

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(execLinked.Token);
            }
            catch (OperationCanceledException) when (commandTimer.IsCancellationRequested && !ct.IsCancellationRequested && !slot.WasStopped)
            {
                timedOut = true;
                await KillProcessGroupAsync(process, grace: true);
            }
            catch (OperationCanceledException)
            {
                await KillProcessGroupAsync(process, grace: false);
                await WaitQuietlyAsync(feedTask, DrainGrace);
                await WaitQuietlyAsync(stdoutTask, DrainGrace);
                await WaitQuietlyAsync(stderrTask, DrainGrace);
                if (ct.IsCancellationRequested) throw new OperationCanceledException("The request was abandoned.", ct);
                return ([], [], -1, RunEnd.Lost, counter.Cut, checkpoint);
            }

            await WaitQuietlyAsync(feedTask, DrainGrace);
            await WaitQuietlyAsync(Task.WhenAll(stdoutTask, stderrTask), DrainGrace);

            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : [];
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : [];
            if (timedOut)
            {
                var exit = process.HasExited ? process.ExitCode : KilledExit;
                if (exit == 0) exit = TimeoutExit;
                return (stdout, stderr, exit, RunEnd.TimedOut, counter.Cut, checkpoint);
            }

            return (stdout, stderr, process.ExitCode, RunEnd.Exited, counter.Cut, checkpoint);
        }
    }

    private ProcessStartInfo BuildStartInfo(string workspaceDir, RunSpec spec, LoopbackEgressProxy? proxy)
    {
        var fileName = HasSetsid ? "/usr/bin/setsid" : spec.Argv[0];
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workspaceDir,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (HasSetsid)
        {
            psi.ArgumentList.Add("--");
            foreach (var arg in spec.Argv) psi.ArgumentList.Add(arg);
        }
        else
        {
            foreach (var arg in spec.Argv.Skip(1)) psi.ArgumentList.Add(arg);
        }

        psi.Environment.Clear();
        var env = psi.Environment;
        env["HOME"] = workspaceDir;
        env["PWD"] = workspaceDir;
        env["PATH"] = string.Join(':',
            "/usr/local/sbin",
            "/usr/local/bin",
            "/usr/sbin",
            "/usr/bin",
            "/sbin",
            "/bin",
            Path.Join(workspaceDir, ".local", "bin"),
            Path.Join(workspaceDir, ".npm-global", "bin"),
            Path.Join(workspaceDir, ".local", "share", "mise", "shims"),
            Path.Join(workspaceDir, ".dotnet", "tools"));
        env["LANG"] = "C.UTF-8";
        env["TZ"] = "UTC";
        env["PYTHONNOUSERSITE"] = "1";
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        env["DOTNET_NOLOGO"] = "1";
        env["PIP_REQUIRE_VIRTUALENV"] = "1";
        env["NPM_CONFIG_PREFIX"] = Path.Join(workspaceDir, ".npm-global");
        env["XDG_CACHE_HOME"] = Path.Join(workspaceDir, ".cache");
        env["XDG_CONFIG_HOME"] = Path.Join(workspaceDir, ".config");
        env["DOTNET_CLI_HOME"] = Path.Join(workspaceDir, ".dotnet");
        env["UV_CACHE_DIR"] = Path.Join(workspaceDir, ".cache", "uv");
        env["PIP_CACHE_DIR"] = Path.Join(workspaceDir, ".cache", "pip");

        if (proxy is not null)
        {
            var proxyUrl = $"http://127.0.0.1:{proxy.Port.ToString(CultureInfo.InvariantCulture)}";
            env["HTTP_PROXY"] = proxyUrl;
            env["HTTPS_PROXY"] = proxyUrl;
            env["http_proxy"] = proxyUrl;
            env["https_proxy"] = proxyUrl;
            env["NO_PROXY"] = MachineProfile.NoProxy;
            env["no_proxy"] = MachineProfile.NoProxy;
            env["NODE_USE_ENV_PROXY"] = "1";
            env["MESHSTEAD_PROXY_PORT"] = proxy.Port.ToString(CultureInfo.InvariantCulture);
            env["MESHSTEAD_EGRESS_SOCK"] = egress.SocketPath(spec.Workspace);
        }

        if (spec.ExtraEnvironment is not null)
        {
            foreach (var entry in spec.ExtraEnvironment)
            {
                var eq = entry.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0) env[entry[..eq]] = entry[(eq + 1)..];
            }
        }
        return psi;
    }

    private async Task<LoopbackEgressProxy> EnsureProxyAsync(WorkspaceSlot slot, string key, CancellationToken ct)
    {
        await egress.EnsureAsync(key, ct);
        return slot.EnsureProxy(egress.SocketPath(key), _proxyPorts);
    }

    private async Task<CheckpointState> EnsureCheckpointAsync(WorkspaceSlot slot, string key, string id, TimeSpan budget, CancellationToken ct)
    {
        var checkpointDir = CheckpointDir(key, id);
        if (Directory.Exists(checkpointDir)) return CheckpointState.Existing;
        if (budget <= TimeSpan.Zero) return CheckpointState.Failed;

        var stepLimit = TimeSpan.FromSeconds(_settings.CheckpointSeconds);
        if (budget < stepLimit) stepLimit = budget;
        using var copyTimer = new CancellationTokenSource(stepLimit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, copyTimer.Token);

        try
        {
            await slot.Gate.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CheckpointState.Failed;
        }

        try
        {
            if (Directory.Exists(checkpointDir)) return CheckpointState.Existing;
            var workspaceDir = WorkspaceDir(key);
            EnsureDirectory(workspaceDir);
            EnsureDirectory(CheckpointRoot(key));
            var partial = checkpointDir + ".partial." + Guid.NewGuid().ToString("N")[..8];
            if (!await CopyDirectoryAsync(workspaceDir, partial, linked.Token))
            {
                DeleteDirectoryQuietly(partial);
                return CheckpointState.Failed;
            }
            Directory.Move(partial, checkpointDir);
            PruneCheckpoints(CheckpointRoot(key), keepId: id);
            return CheckpointState.Created;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log.LogWarning("Checkpoint in {Workspace} failed: {ExceptionType}", key, e.GetType().Name);
            return CheckpointState.Failed;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct) =>
        RestoreAsync(workspace, checkpoint, replaceCopy: false, ct);

    public async Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct)
    {
        var key = CheckedKey(workspace);
        var id = CheckedCheckpoint(checkpoint);
        var slot = GetSlot(key);
        ct.ThrowIfCancellationRequested();

        await slot.Gate.WaitAsync(ct);
        try
        {
            var sourceDir = CheckpointDir(key, id);
            if (!Directory.Exists(sourceDir)) return false;

            await slot.CancelActiveRunsAsync();

            var workspaceDir = WorkspaceDir(key);
            EnsureDirectory(workspaceDir);

            using var stepCts = new CancellationTokenSource(RestoreCopyTimeout, time);
            if (!id.StartsWith("undo-", StringComparison.Ordinal))
            {
                var beforeId = CheckpointId.BeforeUndoOf(id);
                var beforeDir = CheckpointDir(key, beforeId);
                if (replaceCopy || !Directory.Exists(beforeDir))
                {
                    var partialBefore = beforeDir + ".partial." + Guid.NewGuid().ToString("N")[..8];
                    if (!await CopyDirectoryAsync(workspaceDir, partialBefore, stepCts.Token))
                    {
                        DeleteDirectoryQuietly(partialBefore);
                        throw new CheckpointFailedException(Checkpoints.NothingRestored);
                    }
                    DeleteDirectoryQuietly(beforeDir);
                    Directory.Move(partialBefore, beforeDir);
                }
            }

            var restoring = $"{workspaceDir}.restoring.{Guid.NewGuid():N}";
            if (!await CopyDirectoryAsync(sourceDir, restoring, stepCts.Token))
            {
                DeleteDirectoryQuietly(restoring);
                throw new CheckpointFailedException(Checkpoints.NothingRestored);
            }

            var oldDir = $"{workspaceDir}.old.{Guid.NewGuid():N}";
            try
            {
                if (Directory.Exists(workspaceDir)) Directory.Move(workspaceDir, oldDir);
                Directory.Move(restoring, workspaceDir);
            }
            catch (Exception e)
            {
                log.LogError("Restore swap in {Workspace} failed: {ExceptionType}", key, e.GetType().Name);
                if (!Directory.Exists(workspaceDir) && Directory.Exists(oldDir))
                {
                    try { Directory.Move(oldDir, workspaceDir); }
                    catch { throw new CheckpointFailedException(Checkpoints.RestoreIncomplete(id), halfRestored: true); }
                }
                DeleteDirectoryQuietly(restoring);
                throw new CheckpointFailedException(Checkpoints.NothingRestored);
            }
            DeleteDirectoryQuietly(oldDir);

            if (id.StartsWith("undo-", StringComparison.Ordinal))
                DeleteDirectoryQuietly(sourceDir);

            return true;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public async Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var key = CheckedKey(workspace);
        foreach (var id in ids) CheckedCheckpoint(id);
        if (ids.Count == 0) return;

        var slot = GetSlot(key);
        await slot.Gate.WaitAsync(ct);
        try
        {
            foreach (var id in ids)
                DeleteDirectoryQuietly(CheckpointDir(key, id));
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public Task<IReadOnlyList<string>> ListWorkspacesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        AddWorkspaceKeys(keys, WorkspacesRoot, ct);
        AddWorkspaceKeys(keys, CheckpointsRoot, ct);
        return Task.FromResult<IReadOnlyList<string>>([.. keys.Order(StringComparer.Ordinal)]);
    }

    private static void AddWorkspaceKeys(HashSet<string> keys, string root, CancellationToken ct)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                if (WorkspaceKey.IsValid(name))
                    keys.Add(name);
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Removed between Exists and EnumerateDirectories.
        }
    }

    public async Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct)
    {
        var key = CheckedKey(workspace);
        var dir = WorkspaceDir(key);
        if (!Directory.Exists(dir)) return new WorkspaceUsage(0, 0, false);

        var spec = new RunSpec(key, UsageArgv.For(_settings.UsageEntryLimit), null, TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds), 64, null);
        var result = await RunAsync(spec, ct);
        return UsageArgv.Read(result) ?? throw new InvalidOperationException("The workspace could not be measured.");
    }

    public async Task StopAsync(string workspace, CancellationToken ct)
    {
        var key = CheckedKey(workspace);
        if (_slots.TryGetValue(key, out var slot))
            await slot.StopAsync(_proxyPorts);
        await egress.CloseAsync(key);
    }

    public async Task DeleteWorkspaceAsync(string workspace, CancellationToken ct)
    {
        var key = CheckedKey(workspace);
        var slot = GetSlot(key);
        await slot.Gate.WaitAsync(ct);
        try
        {
            await slot.StopAsync(_proxyPorts);
            await egress.CloseAsync(key);
            DeleteDirectoryQuietly(WorkspaceDir(key));
            DeleteDirectoryQuietly(CheckpointRoot(key));
            DeleteDirectoryQuietly(ProcessArgv.BaseDir(key));
            _slots.TryRemove(key, out _);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public async Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct)
    {
        var key = CheckedKey(workspace);
        if (WorkspaceKey.IsScratch(key)) return new ListeningPorts([], Running: false);

        var running = _slots.ContainsKey(key) || Directory.Exists(WorkspaceDir(key));
        if (!running) return new ListeningPorts([], Running: false);

        var sb = new StringBuilder();
        foreach (var path in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            if (File.Exists(path))
            {
                try { sb.AppendLine(await File.ReadAllTextAsync(path, ct)); }
                catch (IOException) { }
            }
        }
        var ports = PortScanner.ParseProcNetTcp(sb.ToString())
            .Where(p => p != PreviewGatewayPort && !_proxyPorts.ContainsKey(p))
            .ToList();
        return new ListeningPorts(ports, Running: true);
    }

    public async Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
    {
        var key = CheckedKey(workspace);
        if (WorkspaceKey.IsScratch(key)) throw new SandboxTcpConnectException("A scratch workspace cannot be previewed.");
        if (!PreviewPort.IsAllowed(port)) throw new ArgumentOutOfRangeException(nameof(port), "That port cannot be previewed.");
        if (port == PreviewGatewayPort || _proxyPorts.ContainsKey(port))
            throw new SandboxTcpConnectException($"Port {port} is reserved by the sandbox service.");

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = new CancellationTokenSource(TcpConnectTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, linked.Token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            socket.Dispose();
            throw new SandboxTcpConnectException($"Could not connect to port {port} in {key}.", e);
        }
    }

    private WorkspaceSlot GetSlot(string key) => _slots.GetOrAdd(key, static _ => new WorkspaceSlot());

    private async Task<bool> CopyDirectoryAsync(string source, string destination, CancellationToken ct)
    {
        EnsureDirectory(destination);
        if (OperatingSystem.IsLinux() && File.Exists("/bin/cp"))
        {
            var psi = new ProcessStartInfo("/bin/cp")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-a");
            psi.ArgumentList.Add("--reflink=auto");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(source.TrimEnd('/') + "/.");
            psi.ArgumentList.Add(destination.TrimEnd('/') + "/");
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            try
            {
                await proc.WaitForExitAsync(ct);
                return proc.ExitCode == 0;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
        }
        CopyTreeFallback(source, destination);
        return true;
    }

    private static void CopyTreeFallback(string source, string destination)
    {
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            Directory.CreateDirectory(Path.Join(destination, rel));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            File.Copy(file, Path.Join(destination, rel), overwrite: true);
        }
    }

    private void PruneCheckpoints(string root, string keepId)
    {
        if (!Directory.Exists(root)) return;
        var entries = new DirectoryInfo(root).EnumerateDirectories()
            .Where(d => CheckpointId.IsValid(d.Name) && !d.Name.StartsWith("undo-", StringComparison.Ordinal) && d.Name != keepId)
            .OrderByDescending(d => d.CreationTimeUtc)
            .ToList();

        var maxAge = TimeSpan.FromDays(_settings.CheckpointDays);
        var cutoff = time.GetUtcNow().UtcDateTime - maxAge;
        var keepLimit = Math.Max(0, _settings.KeepCheckpoints - 1);
        for (var i = 0; i < entries.Count; i++)
        {
            if (i >= keepLimit || entries[i].CreationTimeUtc < cutoff)
                DeleteDirectoryQuietly(entries[i].FullName);
        }
    }

    private static async Task KillProcessGroupAsync(Process process, bool grace)
    {
        int pid;
        try { pid = process.Id; }
        catch (InvalidOperationException) { return; }

        if (OperatingSystem.IsLinux() && HasSetsid && pid > 1)
        {
            if (grace)
            {
                _ = Kill(-pid, SigTerm);
                using var wait = new CancellationTokenSource(KillGrace);
                try { await process.WaitForExitAsync(wait.Token); return; }
                catch (OperationCanceledException) { }
                catch (InvalidOperationException) { return; }
            }
            _ = Kill(-pid, SigKill);
        }
        try { process.Kill(entireProcessTree: true); } catch { }
        try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
    }

    private static async Task FeedStdinAsync(Process process, string? stdin)
    {
        try
        {
            if (!string.IsNullOrEmpty(stdin))
            {
                var bytes = Utf8NoBom.GetBytes(stdin);
                await process.StandardInput.BaseStream.WriteAsync(bytes);
            }
            process.StandardInput.Close();
        }
        catch (Exception)
        {
            // Child exited before reading stdin.
        }
    }

    private static async Task<byte[]> ReadBufferedAsync(Stream stream, OutputBudget budget)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            var keep = budget.Take(read);
            if (keep > 0) ms.Write(buffer, 0, keep);
        }
        return ms.ToArray();
    }

    private static async Task<byte[]> StreamStdoutAsync(Stream stream, StreamSink sink)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            await sink.SendAsync(buffer.AsMemory(0, read));
        }
        return [];
    }

    private static async Task<byte[]> DrainAsync(Stream stream)
    {
        var buffer = new byte[16 * 1024];
        while (await stream.ReadAsync(buffer) > 0) { }
        return [];
    }

    private static async Task WaitQuietlyAsync(Task task, TimeSpan timeout)
    {
        try { await task.WaitAsync(timeout); }
        catch (Exception) { }
    }

    private static void EnsureDirectory(string path)
    {
        if (Directory.Exists(path)) return;
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (Exception) { }
        }
    }

    private static void SweepTempDirectories(string parent)
    {
        if (!Directory.Exists(parent)) return;
        foreach (var dir in Directory.EnumerateDirectories(parent))
        {
            var name = Path.GetFileName(dir);
            if (name.Contains(".partial.", StringComparison.Ordinal)
                || name.Contains(".restoring.", StringComparison.Ordinal)
                || name.Contains(".old.", StringComparison.Ordinal))
            {
                DeleteDirectoryQuietly(dir);
            }
        }
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception) { }
    }

    private static string CheckedKey(string key) =>
        WorkspaceKey.IsValid(key) ? key : throw new ArgumentException("Not a workspace key.", nameof(key));

    private static string CheckedCheckpoint(string id) =>
        CheckpointId.IsValid(id) ? id : throw new ArgumentException("Not a checkpoint id.", nameof(id));

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int sig);

    private sealed class OutputBudget(int maxBytes)
    {
        private int _remaining = Math.Max(0, maxBytes);
        private int _cut;

        public bool Cut => Volatile.Read(ref _cut) != 0;

        public int Take(int requested)
        {
            if (requested <= 0) return 0;
            while (true)
            {
                var current = Volatile.Read(ref _remaining);
                if (current <= 0)
                {
                    Volatile.Write(ref _cut, 1);
                    return 0;
                }
                var grant = Math.Min(current, requested);
                if (Interlocked.CompareExchange(ref _remaining, current - grant, current) == current)
                {
                    if (grant < requested) Volatile.Write(ref _cut, 1);
                    return grant;
                }
            }
        }
    }

    private sealed class StreamSink(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout, CancellationTokenSource broken)
    {
        private long _bytes;
        private volatile bool _broken;
        public long Bytes => Interlocked.Read(ref _bytes);
        public bool Broken => _broken;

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
                try { broken.Cancel(); } catch (Exception) { }
            }
        }
    }

    private sealed class WorkspaceSlot
    {
        private readonly Lock _stateLock = new();
        private CancellationTokenSource _runs = new();
        private LoopbackEgressProxy? _proxy;
        private volatile bool _stopped;

        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool WasStopped => _stopped;

        public CancellationTokenSource CreateRunTokenSource(CancellationToken parent)
        {
            lock (_stateLock)
            {
                _stopped = false;
                return CancellationTokenSource.CreateLinkedTokenSource(_runs.Token, parent);
            }
        }

        public LoopbackEgressProxy EnsureProxy(string socketPath, ConcurrentDictionary<int, byte> ports)
        {
            lock (_stateLock)
            {
                if (_proxy is not null) return _proxy;
                _proxy = LoopbackEgressProxy.Start(socketPath);
                ports[_proxy.Port] = 0;
                return _proxy;
            }
        }

        public async Task CancelActiveRunsAsync()
        {
            CancellationTokenSource previous;
            lock (_stateLock)
            {
                _stopped = true;
                previous = _runs;
                _runs = new CancellationTokenSource();
            }
            try { await previous.CancelAsync(); } catch (ObjectDisposedException) { }
            previous.Dispose();
        }

        public async Task StopAsync(ConcurrentDictionary<int, byte> ports)
        {
            LoopbackEgressProxy? proxy;
            lock (_stateLock)
            {
                proxy = _proxy;
                _proxy = null;
            }
            await CancelActiveRunsAsync();
            if (proxy is not null)
            {
                ports.TryRemove(proxy.Port, out _);
                await proxy.DisposeAsync();
            }
        }

        public async Task DisposeAsync(ConcurrentDictionary<int, byte> ports)
        {
            await StopAsync(ports);
            Gate.Dispose();
        }
    }
}
