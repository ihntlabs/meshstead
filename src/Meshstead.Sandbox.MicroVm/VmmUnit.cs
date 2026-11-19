using System.Globalization;
using System.Text.RegularExpressions;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>What <c>systemctl --user show</c> says about a unit. A unit that has ended and been collected reads as inactive and not-found.</summary>
public sealed record UnitState(string ActiveState, string SubState, string LoadState, string Result, int? ExecMainStatus, string InvocationId, int? MainPid, string ControlGroup)
{
    public bool IsRunning => ActiveState is "active" or "activating" or "deactivating" or "reloading" or "refreshing";
}

/// <summary>How a unit ended: systemd's <c>Result</c> and the main process's exit status. Never anything the guest printed.</summary>
public sealed record UnitResult(string Result, int? ExecMainStatus);

/// <summary>
/// One machine's VMM as a transient service of the running account's own systemd user manager, started with
/// <c>systemd-run --user</c> and driven with <c>systemctl --user</c>, both by absolute path; the child gets only
/// <c>XDG_RUNTIME_DIR</c> and <c>DBUS_SESSION_BUS_ADDRESS</c>.
/// <para>
/// D3-ONLY, TO BE DELETED IN T6. This was the launcher of the transient-unit design, which failed its gate (T1 row 10: the service's
/// Docker container cannot drive the user manager). D3 is ruled option B: the VMM is a direct child of the service. Only the T1
/// harness still launches through this class; T6 replaces it and re-runs the boot rows under the direct-child launcher.
/// </para>
/// </summary>
public sealed partial class VmmUnit(string systemdRun = VmmUnit.SystemdRun, string systemctl = VmmUnit.Systemctl)
{
    public const string SystemdRun = "/usr/bin/systemd-run";
    public const string Systemctl = "/usr/bin/systemctl";

    /// <summary>The most threads the VMM may have (its vCPUs, one per device, and its own).</summary>
    public const int TasksMax = 64;

    private static readonly TimeSpan CommandLimit = TimeSpan.FromSeconds(10);

    /// <summary><c>meshstead-vm-&lt;prefix&gt;-&lt;id16&gt;.service</c>: the install's prefix and the key's hash, never the key.</summary>
    public static string Name(string prefix, string id16)
    {
        MachinePrefix.Check(prefix);
        if (!Id16Pattern().IsMatch(id16)) throw new ArgumentException("Not a machine id (16 lowercase hex digits).", nameof(id16));
        return $"meshstead-vm-{prefix}-{id16}.service";
    }

    /// <summary>The unit's properties: the limits and the hardening of §3, and the probe's or a test's bound when it has one.</summary>
    public static IReadOnlyList<string> Properties(VmmSpec spec)
    {
        var quota = Math.Round(spec.Cpus * 100, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);
        List<string> properties =
        [
            "MemoryMax=" + (spec.MemoryMb + VmmArgv.VmmOverheadMb).ToString(CultureInfo.InvariantCulture) + "M",
            "MemorySwapMax=0",
            "TasksMax=" + TasksMax.ToString(CultureInfo.InvariantCulture),
            "CPUQuota=" + quota + "%",
            "NoNewPrivileges=yes",
            "UMask=0077",
            "KillMode=mixed",
            "TimeoutStopSec=5",
        ];
        if (spec.RuntimeMaxSeconds is { } max) properties.Add("RuntimeMaxSec=" + max.ToString(CultureInfo.InvariantCulture));
        return properties;
    }

    /// <summary>The whole <c>systemd-run</c> argv (after the program) that starts <paramref name="unit"/> running <paramref name="command"/>.</summary>
    public static IReadOnlyList<string> RunArguments(string unit, IReadOnlyList<string> properties, IReadOnlyList<string> command)
    {
        if (!UnitPattern().IsMatch(unit)) throw new ArgumentException("Not a machine unit name.", nameof(unit));
        if (command.Count == 0 || !Path.IsPathFullyQualified(command[0])) throw new ArgumentException("The command must start with a full path.", nameof(command));
        List<string> argv = ["--user", "--quiet", "--collect", "--service-type=exec", "--unit=" + unit];
        foreach (var property in properties) argv.Add("--property=" + property);
        argv.Add("--");
        argv.AddRange(command);
        return argv;
    }

    /// <summary>Starts the machine's VMM as <paramref name="unit"/>. Returns once the VMM has been executed (the unit's type is exec).</summary>
    public async Task StartAsync(string unit, VmmSpec spec, PathMap paths, CancellationToken ct)
    {
        var run = await HostCommand.RunAsync(systemdRun, RunArguments(unit, Properties(spec), VmmArgv.For(spec, paths)), CommandLimit, ct, BusEnvironment());
        if (run.ExitCode != 0) throw new InvalidOperationException($"systemd-run failed ({run.ExitCode}): {run.Stderr.Trim()}");
    }

    public async Task<UnitState> StateAsync(string unit, CancellationToken ct)
    {
        var run = await Systemd(ct, "show", "--property=ActiveState,SubState,LoadState,Result,ExecMainStatus,InvocationID,MainPID,ControlGroup", "--", unit);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0) values[line[..eq]] = line[(eq + 1)..];
        }
        string Get(string name) => values.TryGetValue(name, out var v) ? v : "";
        int? Int(string name) => int.TryParse(Get(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
        return new UnitState(Get("ActiveState"), Get("SubState"), Get("LoadState"), Get("Result"), Int("ExecMainStatus"),
            Get("InvocationID"), Int("MainPID") is > 0 and var pid ? pid : null, Get("ControlGroup"));
    }

    /// <summary>Stops the unit: SIGTERM to the VMM, SIGKILL to what is left after <c>TimeoutStopSec</c>.</summary>
    public async Task StopAsync(string unit, CancellationToken ct) => await Systemd(ct, "stop", "--", unit);

    /// <summary>SIGKILL to every process of the unit.</summary>
    public async Task KillAsync(string unit, CancellationToken ct) => await Systemd(ct, "kill", "--signal=KILL", "--", unit);

    public async Task<UnitResult> ResultAsync(string unit, CancellationToken ct)
    {
        var state = await StateAsync(unit, ct);
        return new UnitResult(state.Result, state.ExecMainStatus);
    }

    private async Task<HostCommand.Outcome> Systemd(CancellationToken ct, params string[] args)
    {
        if (!UnitPattern().IsMatch(args[^1])) throw new ArgumentException("Not a machine unit name.");
        var run = await HostCommand.RunAsync(systemctl, ["--user", .. args], CommandLimit, ct, BusEnvironment());
        // Stopping or killing a unit that has already ended (and been collected) is not an error: callers confirm with StateAsync.
        if (run.ExitCode != 0 && args[0] == "show")
            throw new InvalidOperationException($"systemctl {args[0]} failed ({run.ExitCode}): {run.Stderr.Trim()}");
        return run;
    }

    /// <summary>The two variables that reach the user manager, and nothing else of this process's environment.</summary>
    private static Dictionary<string, string> BusEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) env[name] = value;
        return env;
    }

    [GeneratedRegex("^[0-9a-f]{16}$")]
    private static partial Regex Id16Pattern();

    [GeneratedRegex(@"^meshstead-vm-[A-Za-z0-9][A-Za-z0-9_.-]{0,47}-[0-9a-f]{16}\.service$")]
    private static partial Regex UnitPattern();
}
