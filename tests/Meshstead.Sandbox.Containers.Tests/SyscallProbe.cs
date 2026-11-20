namespace Meshstead.Sandbox.Tests;

/// <summary>
/// A Python script that calls each syscall the seccomp profile changes, with harmless arguments, and prints how it
/// ended: <c>&lt;name&gt; allowed (returned n)</c> or <c>&lt;name&gt; refused &lt;ERRNO&gt;</c>, then whether threads, fork,
/// subprocesses and <c>unshare(CLONE_FS)</c> still work. Each call runs in a fresh child process, so a call that succeeds
/// cannot change what later calls see. Run it as <c>python3 -I -</c> with the script on stdin, or with <c>-c</c>.
/// Numbers for x86_64 and aarch64 (the D0 plan, Evidence E3, with <c>request_key</c> added).
/// </summary>
internal static class SyscallProbe
{
    public const string Python = """
        import ctypes, errno, os, platform, sys, threading, functools
        print = functools.partial(print, flush=True)
        libc = ctypes.CDLL(None, use_errno=True)
        N = {"x86_64": dict(keyctl=250, add_key=248, request_key=249, bpf=321, userfaultfd=323, perf_event_open=298,
                            setns=308, mount=165, pivot_root=155, open_by_handle_at=304, unshare=272, clone=56),
             "aarch64": dict(keyctl=219, add_key=217, request_key=218, bpf=280, userfaultfd=282, perf_event_open=241,
                             setns=268, mount=40, pivot_root=41, open_by_handle_at=265, unshare=97, clone=220)}[platform.machine()]
        N.update(io_uring_setup=425, open_tree=428, fsopen=430, clone3=435)
        def call(name, *args):
            pid = os.fork()
            if pid:
                os.waitpid(pid, 0); return
            ctypes.set_errno(0)
            r = libc.syscall(N[name], *args)
            e = ctypes.get_errno()
            print(f"{name:18} " + (f"allowed (returned {r})" if r >= 0 else f"refused {errno.errorcode.get(e, e)}"))
            os._exit(0)
        call("unshare", 0x10000000)                         # CLONE_NEWUSER
        call("keyctl", 0, ctypes.c_long(-3), 0)             # KEYCTL_GET_KEYRING_ID, session keyring, no create
        call("add_key", b"user", b"probe", b"x", 1, ctypes.c_long(-3))
        call("request_key", b"user", b"probe", None, 0)
        call("io_uring_setup", 1, ctypes.create_string_buffer(120))
        call("bpf", 0, ctypes.create_string_buffer(64), 64)
        call("userfaultfd", 0)
        call("perf_event_open", ctypes.create_string_buffer(128), 0, -1, -1, 0)
        call("setns", -1, 0)
        call("mount", b"none", b"/tmp", b"tmpfs", 0, None)
        call("fsopen", b"tmpfs", 0)
        call("open_tree", -100, b"/", 0)
        call("pivot_root", b"/", b"/")
        call("open_by_handle_at", -100, ctypes.create_string_buffer(136), 0)
        call("clone3", ctypes.create_string_buffer(88), 88)
        # clone(CLONE_NEWUSER|SIGCHLD) in a fresh process, so a success cannot leave this one in a new namespace
        pid = os.fork()
        if pid == 0:
            ctypes.set_errno(0); r = libc.syscall(N["clone"], 0x10000000 | 17, 0, 0, 0, 0)
            if r == 0: os._exit(0)
            print("clone(NEWUSER)     " + ("allowed" if r > 0 else "refused " + errno.errorcode.get(ctypes.get_errno(), "?")), flush=True)
            os._exit(0)
        os.waitpid(pid, 0)
        try:
            os.unshare(os.CLONE_FS); print("unshare(CLONE_FS)  works")
        except OSError as e: print("unshare(CLONE_FS)  refused", errno.errorcode[e.errno])
        t = threading.Thread(target=lambda: None); t.start(); t.join(); print("thread             works")
        pid = os.fork()
        if pid == 0: os._exit(7)
        print("fork               works, child exit", os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1]))
        import subprocess; print("subprocess         exit", subprocess.run(["true"]).returncode)
        """;

    /// <summary>The probe's output as name → outcome, with the padding collapsed: <c>unshare</c> → <c>refused EPERM</c>.</summary>
    public static IReadOnlyDictionary<string, string> Read(string output)
    {
        var lines = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1) lines[parts[0]] = string.Join(' ', parts[1..]);
        }
        return lines;
    }
}
