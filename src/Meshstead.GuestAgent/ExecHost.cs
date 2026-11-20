using System.Diagnostics;
using System.Runtime.InteropServices;
using Meshstead.GuestProtocol;

namespace Meshstead.GuestAgent;

/// <summary>The guest's profile (<c>meshstead.profile=</c> on its kernel command line).</summary>
public enum Profile { Person, Room, Scratch, Probe }

/// <summary>
/// The programs every spawn starts with, from the read-only lower (the guest's root image, at <see cref="Lower"/>): never from
/// the merged root, which a person's root can change, and never through PATH.
/// <para>
/// A dynamically linked program run from the lower still takes its loader (<c>PT_INTERP</c>, an absolute path) from the merged
/// root, so the lower's binaries are started through the lower's own loader, with the lower's libraries and without the merged
/// root's <c>ld.so.cache</c>: <c>&lt;lower&gt;/lib64/ld-linux-x86-64.so.2 --inhibit-cache --library-path &lt;lower libs&gt; &lt;program&gt;</c>.
/// </para>
/// </summary>
public sealed record Heads(string Loader, string LibraryPath)
{
    public const string Lower = "/run/meshstead/ro";
    public const string Shell = Lower + "/bin/sh";
    public const string Setsid = Lower + "/usr/bin/setsid";
    public const string Setpriv = Lower + "/usr/bin/setpriv";

    /// <summary>The lower's loader and libraries for this machine's architecture.</summary>
    public static Heads ForThisMachine() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => new(Lower + "/lib64/ld-linux-x86-64.so.2", Lower + "/lib/x86_64-linux-gnu:" + Lower + "/usr/lib/x86_64-linux-gnu"),
        Architecture.Arm64 => new(Lower + "/lib/ld-linux-aarch64.so.1", Lower + "/lib/aarch64-linux-gnu:" + Lower + "/usr/lib/aarch64-linux-gnu"),
        var other => throw new PlatformNotSupportedException($"No guest agent for {other}."),
    };

    /// <summary>The argv prefix that runs <paramref name="program"/> (from the lower) through the lower's loader.</summary>
    public IReadOnlyList<string> Run(string program) => [Loader, "--inhibit-cache", "--library-path", LibraryPath, program];

    /// <summary>The same, as shell words (every piece is a fixed path without a quote).</summary>
    public string RunWords(string program) => string.Join(' ', Run(program).Select(w => "'" + w + "'"));

    /// <summary>
    /// The whole argv of a command: the lower's <c>sh</c> moves itself into the command's cgroup (<c>work</c> for the agent,
    /// <c>infra</c> for root), then becomes the lower's <c>setsid</c> (a session and process group of its own, which the group killer
    /// ends) and, for the agent, the lower's <c>setpriv</c> as 10001 with no supplementary groups (<c>--clear-groups</c>: no
    /// group file is read) and no capabilities (and no new privileges in a scratch machine), which runs <paramref name="argv"/>.
    /// No head is looked up through PATH.
    /// <para>
    /// NOT name-free (a T12 item): util-linux setpriv resolves <c>--reuid=10001</c> and <c>--regid=10001</c> with getpwnam and
    /// getgrnam first and only then as numbers, so a line <c>10001:x:0:0:…</c> in the layer's /etc/passwd would make every agent
    /// exec uid 0 with every capability, and one in /etc/group gid 0. guest-init binds the image's nsswitch.conf (files and dns
    /// only), which keeps planted name service modules out, but <c>files</c> still reads the layer's passwd and group. For rooms
    /// and scratch machines, T12 binds the lower's /etc/passwd and /etc/group read-only or makes the drop name-free.
    /// </para>
    /// </summary>
    public IReadOnlyList<string> Command(bool asRoot, Profile profile, IReadOnlyList<string> argv)
    {
        var agent = GuestUsers.Agent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var script = asRoot
            ? "echo 0 > /sys/fs/cgroup/infra/cgroup.procs && exec " + RunWords(Setsid) + " \"$@\""
            : "echo 0 > /sys/fs/cgroup/work/cgroup.procs && exec " + RunWords(Setsid) + " " + RunWords(Setpriv)
              + $" --reuid={agent} --regid={agent} --clear-groups" + (profile == Profile.Scratch ? " --no-new-privs" : "") + " -- \"$@\"";
        return [.. Run(Shell), "-c", script, "sh", .. argv];
    }

    /// <summary>
    /// The lower's Python. <c>/usr/bin/python3</c> is a relative link to the versioned binary beside it, so it resolves inside the
    /// lower (the guest image's build checks that); the image's <c>meshstead-egress</c> name is an absolute link, which would resolve
    /// in the merged root, so it is not used here.
    /// </summary>
    public const string Python = Lower + "/usr/bin/python3";

    /// <summary>The runtime image's forwarder script, from the lower.</summary>
    public const string ForwarderScript = Lower + "/usr/local/libexec/meshstead/egress.py";

    /// <summary>
    /// The forwarder's argv: into <c>infra</c>, then as <see cref="GuestUsers.Forwarder"/> with no groups, no capabilities and no
    /// new privileges, the lower's Python through the lower's loader, isolated (<c>-I</c>: no <c>PYTHON*</c> variable, no user
    /// site, not the script's folder on its path) and without <c>site</c> (<c>-S</c>), running the lower's forwarder script. It finds
    /// its standard library beside the binary it was started as, in the lower. It is handed the agent's listener on
    /// 127.0.0.1:3128 (<see cref="GuestAgent.Forwarder"/>).
    /// </summary>
    public IReadOnlyList<string> Forwarder()
    {
        var uid = GuestUsers.Forwarder.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var script = "echo 0 > /sys/fs/cgroup/infra/cgroup.procs && exec " + RunWords(Setpriv)
            + $" --reuid={uid} --regid={uid} --clear-groups --no-new-privs -- \"$@\"";
        return [.. Run(Shell), "-c", script, "sh", .. Run(Python), "-I", "-S", ForwarderScript];
    }
}

/// <summary>Starts the host's commands in this guest.</summary>
public sealed class ExecHost(Heads heads, Profile profile)
{
    /// <summary>Starts <paramref name="request"/>: its stdin, stdout and stderr are pipes, its environment exactly the request's.</summary>
    public Process Start(ExecRequest request)
    {
        var argv = heads.Command(request.User == ExecRequest.RootUser, profile, request.Argv);
        var start = new ProcessStartInfo(argv[0])
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = request.Cwd,
        };
        foreach (var arg in argv.Skip(1)) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var entry in request.Env)
        {
            var eq = entry.IndexOf('=', StringComparison.Ordinal);
            start.Environment[entry[..eq]] = entry[(eq + 1)..];
        }
        return Process.Start(start) ?? throw new InvalidOperationException("The command did not start.");
    }
}
