using Meshstead.GuestProtocol;
using Meshstead.GuestAgent;

// The guest agent: started by guest-init (under catatonit, PID 1) once the guest is set up, as root, from the read-only lower
// through the lower's loader, as `guest-agent --secret-device /dev/vdX`. When it ends, for any reason, guest-init powers the VM
// off and the VMM exits.
Native.SetName("guest-agent");
// Every blocking read (a connection waiting for its first frame, a command's pipes) holds a pool thread: enough of them from the
// start for the connection cap and a margin, so idle connections up to the cap do not hold a command up waiting for the pool to
// grow (measured: 100 idle connections, a command in about 30 ms).
ThreadPool.GetMinThreads(out var workers, out var io);
ThreadPool.SetMinThreads(Math.Max(workers, Admission.DefaultMax + 32), Math.Max(io, Admission.DefaultMax + 32));
var secret = Guest.ReadBootSecret(args);
var profile = Guest.ReadProfile();
var hello = new GuestHello(GuestWire.Version, Guest.ReadWorkspace());
var heads = Heads.ForThisMachine();
var exec = new ExecHost(heads, profile);
var binding = new BootBinding(secret);

// Before the agent listens, so the forwarder's port is the agent's before any command can run.
Forwarder.Start(heads);

using var listener = VsockListener.Listen(GuestPorts.Agent);
var admission = new Admission(stream => new Connection(stream, binding, exec.Start, hello).RunAsync());
while (true)
{
    var (stream, peer) = listener.Accept();
    _ = admission.Handle(stream, peer);
}

namespace Meshstead.GuestAgent
{
    /// <summary>What the guest's own setup says: the profile on the kernel command line and the workspace's mount (guest-init).</summary>
    internal static class Guest
    {
        /// <summary>
        /// The boot's secret, from the device guest-init names (<c>--secret-device</c>: the disk whose serial is
        /// <c>meshstead-boot</c>, its node root's 0600): its first 32 bytes, read once; the node is then removed, so nothing in the
        /// guest can open it again but by making a node, which needs root. Never in an argv, a variable or a file of the merged
        /// root. Any failure ends the agent (and so powers the VM off).
        /// </summary>
        public static BootSecret ReadBootSecret(string[] args)
        {
            if (args is not ["--secret-device", var device] || !device.StartsWith("/dev/vd", StringComparison.Ordinal))
                throw new ArgumentException("usage: guest-agent --secret-device /dev/vdX");
            var bytes = new byte[GuestLimits.SecretBytes];
            using (var disk = new FileStream(device, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
                disk.ReadExactly(bytes);
            File.Delete(device);
            if (bytes.All(b => b == 0)) throw new InvalidDataException("The boot secret disk is empty.");
            var secret = BootSecret.From(bytes);
            Array.Clear(bytes);
            return secret;
        }

        public static Profile ReadProfile()
        {
            foreach (var arg in File.ReadAllText("/proc/cmdline").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (arg.StartsWith("meshstead.profile=", StringComparison.Ordinal))
                    return arg["meshstead.profile=".Length..] switch
                    {
                        "person" => Profile.Person,
                        "room" => Profile.Room,
                        "probe" => Profile.Probe,
                        // Anything else gets the strictest profile.
                        _ => Profile.Scratch,
                    };
            return Profile.Scratch;
        }

        public static WorkspaceState ReadWorkspace()
        {
            try
            {
                return File.ReadAllText("/run/meshstead/workspace").Trim() == "ok" ? WorkspaceState.Ok : WorkspaceState.Unmountable;
            }
            catch (IOException)
            {
                return WorkspaceState.Unmountable;
            }
        }
    }
}
