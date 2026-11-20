using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Meshstead.GuestProtocol;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// The microVM doctor (the plan's section 6): whether microVMs can run on this computer, from inside the service's own process and
/// container, and if not, why, in one sentence that names the fix. The checks run in this order and the first failure is the answer,
/// so the cheap ones always come before the one that boots a machine:
/// <list type="number">
/// <item>the VM folder's settings (a long socket path among them), and the folder: the sandbox account's own, mode 0700;</item>
/// <item>the <c>kvm</c> group (the group that owns <c>/dev/kvm</c> is one of the service's and the one it was given) and
/// <c>/dev/kvm</c> itself (opens read-write, API version 12): <see cref="KvmProbe"/>;</item>
/// <item>the container's bounds (a memory cap that fits <c>TotalMemoryMb</c> and 512 MiB, no swap): <see cref="ContainerBounds"/>;</item>
/// <item>the shared files: the VMM and the kernel match the checksums in the shared folder's own <c>bin/versions.env</c> (which fetch.sh writes
/// beside them, so this proves the kit agrees with itself, not that it is the version <c>deploy/vm/versions.env</c> now pins: an upgrade must
/// re-run <c>deploy/build-runtime.sh</c>), the root image is there, its
/// <c>root.json</c> is a guest root whose guest protocol is this sandbox's, and no container engine socket is reachable;</item>
/// <item>the probe boot: a VMM boots the real kernel and root as the <see cref="GuestProfile.Probe"/> machine (no serial, no console),
/// its agent answers the Hello with a guest protocol equal to <c>root.json</c>'s, and the VMM is killed and reaped. Bounded by
/// <see cref="ProbeSeconds"/>: a VMM still alive then is killed, so the check cannot hang.</item>
/// </list>
/// Nothing the guest writes is read: the probe's whole answer is the agent's Hello frame.
/// </summary>
internal sealed class MicroVmDoctor(IMicroVmHost host, TimeSpan? probeLimit = null)
{
    /// <summary>The longest the probe boot takes before its VMM is killed.</summary>
    public const int ProbeSeconds = 10;

    /// <summary>After the kill, the longest to wait for the reap.</summary>
    private static readonly TimeSpan ReapLimit = TimeSpan.FromSeconds(5);

    public const string NotSetUp = "microVMs are not set up on this computer. Run deploy/vm/setup.sh, which sets them up where this computer supports KVM.";
    public const string NoRootImage = "The microVMs' root image is missing. Run deploy/build-runtime.sh, which builds it.";
    public const string EngineReachable =
        "The container engine's socket is reachable from the sandbox; compose.microvm.yaml must hide it. Run docker compose --project-directory deploy up -d --force-recreate sandbox.";

    public static string NotPrivate(string folder) =>
        $"The microVM folder {folder} must belong to the sandbox account and be mode 0700. Run deploy/vm/setup.sh, which sets it.";

    public static string WrongFile(string name) =>
        $"{name} in the microVMs' shared folder is not the version recorded in the shared folder's own bin/versions.env. Run deploy/build-runtime.sh, which fetches it again.";

    public const string NoPins =
        "The microVMs' shared folder has no bin/versions.env, which records the versions it was built from. Run deploy/build-runtime.sh, which fetches them again.";

    public static string OldGuest(int? said, int wanted) =>
        $"The microVMs' root image has guest protocol {(said is { } n ? n.ToString(CultureInfo.InvariantCulture) : "none")}, and this sandbox needs {wanted.ToString(CultureInfo.InvariantCulture)}. Run deploy/build-runtime.sh, which builds it again.";

    public static string ProbeFailed(string why) =>
        $"A microVM could not be started here ({why}). Run deploy/vm/setup.sh again, and read the sandbox's log.";

    public static string ProbeProtocol(int said, int wanted) =>
        $"The probe machine's guest agent speaks protocol {said.ToString(CultureInfo.InvariantCulture)}, but the root image says {wanted.ToString(CultureInfo.InvariantCulture)}. Run deploy/build-runtime.sh, which builds the root image again.";

    private readonly TimeSpan _probeLimit = probeLimit ?? TimeSpan.FromSeconds(ProbeSeconds);

    /// <summary>Null when microVMs can run here; otherwise the first failing check's sentence.</summary>
    public async Task<string?> CheckAsync(SandboxSettings settings, CancellationToken ct)
    {
        if (FolderProblem(settings) is { } folder) return folder;
        if (host.KvmProblem(settings) is { } kvm) return kvm;
        if (host.Bounds(settings).Refusal is { } bounds) return bounds;
        var shared = await SharedProblemAsync(settings, ct);
        if (shared.Problem is { } problem) return problem;
        return await ProbeAsync(settings, shared.GuestProtocol, ct);
    }

    /// <summary>Check 1.</summary>
    private static string? FolderProblem(SandboxSettings settings)
    {
        if (MicroVmSettings.Problems(settings).FirstOrDefault() is { } wrong) return wrong;
        var vm = settings.VmFolder;
        if (!Directory.Exists(vm)) return NotSetUp;
        return HostStat.Of(vm) is { } stat && stat.Uid == HostStat.EffectiveUid() && stat.Permissions == 0x1C0 ? null : NotPrivate(vm);
    }

    /// <summary>Check 5: the shared files, the root image and its protocol, and the engine's socket.</summary>
    private static async Task<(string? Problem, int GuestProtocol)> SharedProblemAsync(SandboxSettings settings, CancellationToken ct)
    {
        var vm = settings.VmFolder;
        var pins = await ReadPinsAsync(MachineFolders.Hypervisor(vm), ct);
        if (pins is null) return (NoPins, 0);
        foreach (var (file, pin) in new[] { (MachineFolders.Hypervisor(vm), "CH_SHA256_"), (MachineFolders.Kernel(vm), "KERNEL_SHA256_") })
            if (await Sha256Async(file, ct) is not { } sum || !pins.TryGetValue(pin + PinSuffix(), out var wanted) || !string.Equals(sum, wanted, StringComparison.Ordinal))
                return (WrongFile(Path.GetFileName(file)), 0);
        if (!File.Exists(MachineFolders.RootImage(vm))) return (NoRootImage, 0);
        RootImage root;
        try
        {
            root = RootImage.Read(vm);
        }
        catch (FileNotFoundException)
        {
            return (NoRootImage, 0);
        }
        catch (InvalidDataException e)
        {
            return (e.Message == RootImage.Outdated ? RootImage.Outdated : NoRootImage, 0);
        }
        if (root.GuestProtocol != GuestWire.Version) return (OldGuest(root.GuestProtocol, GuestWire.Version), 0);
        return (await EngineSocketProblemAsync(settings, ct), root.GuestProtocol.Value);
    }

    /// <summary>The longest to wait for a connect to the engine's socket before it counts as listening.</summary>
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The container engine's socket is not reachable: it cannot be connected to, and its folder (the endpoint's) holds no socket (the
    /// override must have shadowed it). What cannot be looked at counts as reachable: a folder that cannot be listed, or an entry that
    /// cannot be examined, is not proof of an empty one. No endpoint of its own (blank, or not a <c>unix:</c> one) names no socket, and a
    /// folder that is not there holds none.
    /// </summary>
    private static async Task<string?> EngineSocketProblemAsync(SandboxSettings settings, CancellationToken ct)
    {
        if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "unix") return null;
        // LocalPath, not AbsolutePath: the latter keeps a space as %20, which names a folder that is not there.
        var folder = Path.GetDirectoryName(endpoint.LocalPath);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return null;
        if (await CanConnectAsync(endpoint.LocalPath, ct)) return EngineReachable;
        try
        {
            return Directory.EnumerateFileSystemEntries(folder).Any(e => HostStat.Of(e) is not { } stat || stat.IsSocket) ? EngineReachable : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return EngineReachable;
        }
    }

    /// <summary>True when something answers a connect to <paramref name="path"/> (or does not refuse it within <see cref="ConnectLimit"/>).</summary>
    internal static async Task<bool> CanConnectAsync(string path, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ConnectLimit);
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), limit.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception e) when (e is SocketException or ArgumentException or IOException)
        {
            return false;
        }
    }

    private static string PinSuffix() => RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "AARCH64" : "X86_64";

    /// <summary>The plain <c>KEY=value</c> lines of <c>bin/versions.env</c> beside the VMM (never executed); null when it is not there.</summary>
    private static async Task<Dictionary<string, string>?> ReadPinsAsync(string hypervisor, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetDirectoryName(hypervisor)!, "versions.env");
        if (!File.Exists(path)) return null;
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in await File.ReadAllLinesAsync(path, ct))
            if (line.IndexOf('=') is > 0 and var eq && !line.StartsWith('#'))
                pins[line[..eq]] = line[(eq + 1)..].Trim();
        return pins;
    }

    private static async Task<string?> Sha256Async(string path, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Check 7: boots the probe machine (a scratch workspace of its own, no layer, no serial, no console), waits for the agent's Hello,
    /// compares its protocol with <paramref name="rootProtocol"/> (<c>root.json</c>'s), and always kills the VMM and waits for the reap
    /// before the probe's folder is removed.
    /// </summary>
    private async Task<string?> ProbeAsync(SandboxSettings settings, int rootProtocol, CancellationToken ct)
    {
        var folders = MachineFolders.For(settings.VmFolder, settings.Prefix, WorkspaceKey.ForScratch(Guid.NewGuid()));
        IVmm? vmm = null;
        Task<HelloResult>? hello = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            folders.Create();
            await MachineFolders.CreateSparseExt4(folders.WorkspaceImage, 1, GuestUsers.Agent, ct);
            vmm = host.Launcher.Spawn(new VmmSpec(folders, GuestProfile.Probe, Cpus: 1, MemoryMb: 512, PidsLimit: 256, TmpfsMb: 64, Layer: false));
            limit.CancelAfter(_probeLimit);
            hello = GuestClient.HelloAsync(folders.VsockSocket, vmm.Secret, limit.Token);
            if (await Task.WhenAny(hello, vmm.Exited) != hello) return ProbeFailed("it ended before the guest answered");
            if (await hello is not HelloResult.Bound bound) return ProbeFailed("the guest did not answer as the sandbox's own machine");
            return bound.Hello.Protocol == rootProtocol ? null : ProbeProtocol(bound.Hello.Protocol, rootProtocol);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ProbeFailed($"the guest did not answer within {_probeLimit.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s");
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return ProbeFailed("it could not be started or reached");
        }
        finally
        {
            // The Hello's retry loop ends with its token; the VMM is killed and reaped whatever happened, and its folder goes after it.
            await limit.CancelAsync();
            if (hello is not null) try { await hello; } catch (Exception) { }
            var reaped = true;
            if (vmm is not null)
            {
                vmm.Kill();
                try { await vmm.Exited.WaitAsync(ReapLimit); } catch (TimeoutException) { reaped = false; }
                if (reaped) await vmm.DisposeAsync();
            }
            if (reaped)
                try { if (Directory.Exists(folders.Root)) Directory.Delete(folders.Root, recursive: true); } catch (IOException) { }
        }
    }
}
