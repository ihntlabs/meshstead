using System.Text;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.MicroVm;

namespace Meshstead.Sandbox.MicroVm.Tests;

/// <summary>What a command in a guest ended with: its exit code (null: lost), its stdout and its stderr.</summary>
internal sealed record GuestRun(int? Exit, string Stdout, string Stderr)
{
    public override string ToString() => $"exit {Exit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "lost"}\nstdout:\n{Stdout}\nstderr:\n{Stderr}";
}

/// <summary>
/// One machine of the agent rows, made and booted the product's way: its folders and disks as in the product, its VMM by
/// <see cref="VmmProcess.StartAsync(VmmSpec, CancellationToken)"/> (a direct child of this process, bound with this boot's
/// secret), and every command through <see cref="GuestClient"/>. A normal boot (no test disk): guest-init sets the guest up and
/// runs the agent under catatonit.
/// </summary>
internal sealed class AgentMachine : IAsyncDisposable
{
    private AgentMachine(VmmSpec spec) => Spec = spec;

    public VmmSpec Spec { get; }
    public MachineFolders Folders => Spec.Folders;
    public VmmProcess? Vmm { get; private set; }

    /// <summary>The first exec's environment and folder.</summary>
    public static readonly IReadOnlyList<string> Env = KvmFixture.GuestEnv;

    public static async Task<AgentMachine> CreateAsync(KvmFixture kvm, GuestProfile profile = GuestProfile.Person, int memoryMb = 1024, double cpus = 2)
    {
        var key = "p-" + Guid.NewGuid().ToString("N") + "-agent";
        var folders = MachineFolders.For(kvm.VmDirectory, kvm.Prefix, key);
        folders.Create();
        var kept = profile is GuestProfile.Person or GuestProfile.Room;
        var machine = new AgentMachine(new VmmSpec(folders, profile, cpus, memoryMb, PidsLimit: 1024, TmpfsMb: 512, Layer: kept));
        await MachineFolders.CreateSparseExt4(folders.WorkspaceImage, 2, ownerUid: 10001);
        if (kept) await MachineFolders.CreateSparseExt4(folders.LayerImage, 2);
        return machine;
    }

    /// <summary>Boots the machine (again, after its last VMM ended: the stale socket is removed first) and binds its agent.</summary>
    public async Task<VmmProcess> BootAsync(Func<VmmProcess, Task>? beforeHello = null)
    {
        if (Vmm is not null) await Vmm.DisposeAsync();
        Vmm = null;
        File.Delete(Folders.VsockSocket);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Vmm = await VmmProcess.StartAsync(Spec, limit.Token, beforeHello);
        return Vmm;
    }

    public static async Task<AgentMachine> BootedAsync(KvmFixture kvm, GuestProfile profile = GuestProfile.Person, int memoryMb = 1024)
    {
        var machine = await CreateAsync(kvm, profile, memoryMb);
        try
        {
            await machine.BootAsync();
            return machine;
        }
        catch
        {
            await machine.DisposeAsync();
            throw;
        }
    }

    /// <summary>Runs <paramref name="argv"/> to its end (or <paramref name="limit"/>), feeding it <paramref name="stdin"/> and closing its stdin.</summary>
    public async Task<GuestRun> ExecAsync(ExecUser user, IReadOnlyList<string> argv, string? stdin = null, TimeSpan? limit = null, IReadOnlyList<string>? env = null)
    {
        var vmm = Vmm ?? throw new InvalidOperationException("Not booted.");
        using var deadline = new CancellationTokenSource(limit ?? TimeSpan.FromSeconds(60));
        await using var pending = await GuestClient.PrepareExecAsync(Folders.VsockSocket, vmm.Secret, user, argv, env ?? Env, deadline.Token);
        await using var session = await pending.StartAsync(deadline.Token);
        if (stdin is not null) await session.WriteStdinAsync(Encoding.UTF8.GetBytes(stdin), deadline.Token);
        try { await session.CloseStdinAsync(deadline.Token); } catch (IOException) { }
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            var read = await session.ReadAsync(buffer, deadline.Token);
            if (read.Stream == ExecStream.End) break;
            (read.Stream == ExecStream.Stdout ? stdout : stderr).Write(buffer, 0, read.Count);
        }
        var exit = await session.ExitCodeAsync(deadline.Token);
        return new GuestRun(exit, Encoding.UTF8.GetString(stdout.ToArray()), Encoding.UTF8.GetString(stderr.ToArray()));
    }

    /// <summary>A shell script (the guest's /bin/sh) as <paramref name="user"/>.</summary>
    public Task<GuestRun> ShAsync(ExecUser user, string script, TimeSpan? limit = null) => ExecAsync(user, ["/bin/sh", "-c", script], limit: limit);

    /// <summary>A Python script (the guest's python3, from stdin) as <paramref name="user"/>.</summary>
    public Task<GuestRun> PythonAsync(ExecUser user, string script, TimeSpan? limit = null) =>
        ExecAsync(user, ["/usr/bin/python3", "-I", "-"], stdin: script, limit: limit);

    public async ValueTask DisposeAsync()
    {
        if (Vmm is not null) await Vmm.DisposeAsync();
        if (Directory.Exists(Folders.Root)) Directory.Delete(Folders.Root, recursive: true);
    }
}
