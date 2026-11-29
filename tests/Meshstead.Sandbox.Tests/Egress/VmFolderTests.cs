using System.Runtime.Versioning;
using Meshstead.Sandbox.MicroVm;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests.Egress;

/// <summary>
/// The egress sockets beside the microVMs' folder: the start's sweep knows the folder (<c>vm</c>, by default inside the egress folder),
/// a placement may name no folder outside the egress folder, and a microVM's socket is in its machine's own <c>sock/</c>, which is all
/// the placement owns of the machine's folder.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class VmFolderTests
{
    private const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    [Fact]
    public async Task start_leaves_the_microvm_folder_alone_and_says_nothing_of_it()
    {
        var folder = SandboxEgressArgs.NewFolder();
        Directory.CreateDirectory(Path.Join(folder, "vm", "k"));
        await File.WriteAllTextAsync(Path.Join(folder, "vm", "k", "x"), "x");
        await File.WriteAllTextAsync(Path.Join(folder, "notes"), "n");

        await using var rig = await EgressRig.StartAsync(folder);

        File.ReadAllText(Path.Join(folder, "vm", "k", "x")).ShouldBe("x");
        rig.Log.Lines.ToList().ShouldBe(["Warning: The workspace network folder /srv/egress holds 1 entries not named like a workspace; they were left alone"],
            "the microVMs' folder was counted as a stray entry (control: another one still is)");
    }

    /// <summary>The service makes and deletes the folder a placement names: one outside the egress folder is refused, and nothing there is touched.</summary>
    [Fact]
    public async Task a_placement_folder_outside_the_egress_folder_is_refused()
    {
        var folder = SandboxEgressArgs.NewFolder();
        var outside = SandboxEgressArgs.NewFolder();
        var settings = Settings(folder);
        await using var sockets = new EgressSockets(Options.Create(settings), new Elsewhere(outside), TimeProvider.System, new RecordingLog());
        await sockets.StartAsync(CancellationToken.None);
        Directory.CreateDirectory(Path.Join(outside, EgressRig.KeyA));
        await File.WriteAllTextAsync(Path.Join(outside, EgressRig.KeyA, "kept"), "kept");

        await Should.ThrowAsync<InvalidOperationException>(() => sockets.EnsureAsync(EgressRig.KeyA, CancellationToken.None));
        await Should.ThrowAsync<InvalidOperationException>(() => sockets.CloseAsync(EgressRig.KeyA));

        File.ReadAllText(Path.Join(outside, EgressRig.KeyA, "kept")).ShouldBe("kept", "the service deleted a folder outside the egress folder");
        Directory.GetFileSystemEntries(Path.Join(outside, EgressRig.KeyA)).ShouldBe([Path.Join(outside, EgressRig.KeyA, "kept")]);
    }

    /// <summary>A microVM's socket is <c>sock/v_3128</c> of its own machine folder, 0700; closing it deletes <c>sock/</c> and nothing else of the machine's.</summary>
    [Fact]
    public async Task a_microvm_socket_is_in_its_machines_sock_folder_and_closing_it_keeps_the_disks()
    {
        var folder = SandboxEgressArgs.NewFolder();
        var settings = Settings(folder);
        settings.Prefix = "mstest-egress";
        var placement = new VmEgressPlacement(settings);
        await using var sockets = new EgressSockets(Options.Create(settings), placement, TimeProvider.System, new RecordingLog());
        await sockets.StartAsync(CancellationToken.None);
        var machine = MachineFolders.For(Path.Join(folder, "vm"), settings.Prefix, EgressRig.KeyA);
        machine.Create();
        await File.WriteAllTextAsync(machine.WorkspaceImage, "a workspace");
        await File.WriteAllTextAsync(machine.KeyFile, EgressRig.KeyA);

        await sockets.EnsureAsync(EgressRig.KeyA, CancellationToken.None);

        sockets.SocketPath(EgressRig.KeyA).ShouldBe(machine.EgressSocket);
        Path.Exists(machine.EgressSocket).ShouldBeTrue();
        (File.GetUnixFileMode(machine.Sock) & (UnixFileMode)0x1FF).ShouldBe(Mode0700);
        (File.GetUnixFileMode(machine.EgressSocket) & (UnixFileMode)0x1FF).ShouldBe(Mode0700);

        await sockets.CloseAsync(EgressRig.KeyA);

        Directory.Exists(machine.Sock).ShouldBeFalse("control: the socket's folder is closed with it");
        File.ReadAllText(machine.WorkspaceImage).ShouldBe("a workspace", "closing a microVM's socket deleted its disks");
        File.ReadAllText(machine.KeyFile).ShouldBe(EgressRig.KeyA, "closing a microVM's socket deleted its host folder");
    }

    /// <summary>
    /// The microVMs' folder must sit inside the egress folder for now (the service makes and deletes each machine's <c>sock/</c>): a
    /// VM folder elsewhere gets no socket made or deleted there, and nothing in it is touched.
    /// </summary>
    [Fact]
    public async Task a_microvm_folder_outside_the_egress_folder_gets_no_socket()
    {
        var folder = SandboxEgressArgs.NewFolder();
        var outside = SandboxEgressArgs.NewFolder();
        var settings = Settings(folder);
        settings.VmDirectory = outside;
        var machine = MachineFolders.For(outside, settings.Prefix, EgressRig.KeyA);
        Directory.CreateDirectory(machine.Sock);
        await File.WriteAllTextAsync(Path.Join(machine.Sock, "kept"), "kept");
        await using var sockets = new EgressSockets(Options.Create(settings), new VmEgressPlacement(settings), TimeProvider.System, new RecordingLog());
        await sockets.StartAsync(CancellationToken.None);

        await Should.ThrowAsync<InvalidOperationException>(() => sockets.EnsureAsync(EgressRig.KeyA, CancellationToken.None));
        await Should.ThrowAsync<InvalidOperationException>(() => sockets.CloseAsync(EgressRig.KeyA));

        Directory.GetFileSystemEntries(machine.Sock).ShouldBe([Path.Join(machine.Sock, "kept")], "the service made or deleted something in a VM folder outside the egress folder");
        sockets.IsListening(EgressRig.KeyA).ShouldBeFalse();
    }

    private static SandboxSettings Settings(string folder) => new()
    {
        Token = new string('t', SandboxSettings.MinTokenLength),
        EgressDirectory = folder,
        EgressToken = SandboxEgressArgs.Token,
        EgressCore = "127.0.0.1:9",
    };

    /// <summary>A placement that names a folder outside the egress folder.</summary>
    private sealed class Elsewhere(string outside) : IEgressPlacement
    {
        public string FolderPath(string key) => Path.Join(outside, key);
        public string DirectoryOnHost => outside;
        public string SocketName => "egress.sock";
        public UnixFileMode FolderMode => Mode0700;
        public UnixFileMode SocketMode => Mode0700;
    }
}
