using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        if (args[0] is "-v" or "--version" or "version")
        {
            Console.WriteLine($"meshstead-node {SignalRNodeClient.ClientVersion}");
            return 0;
        }

        var storage = new NodeStorage();
        var command = args[0].ToLowerInvariant();
        var rest = args[1..];

        return command switch
        {
            "pair" => await PairAsync(storage, rest).ConfigureAwait(false),
            "unpair" => Unpair(storage),
            "run" => await RunAsync(storage, rest).ConfigureAwait(false),
            "status" => await StatusAsync(storage).ConfigureAwait(false),
            "policy" => Policy(storage, rest),
            "cua" => await CuaAsync(storage, rest).ConfigureAwait(false),
            "mcp" => await McpAsync(storage, rest).ConfigureAwait(false),
            "approve" => await ApproveAsync(storage, rest).ConfigureAwait(false),
            "service" => Service(storage, rest),
            _ => Unknown(command),
        };
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            meshstead-node — Local Device Bridge for Meshstead

            Commands:
              pair <server-url> --code <MSN-XXXX-YYYY> [--name <device-name>]
                  Exchange a one-time pairing code from Settings -> Devices and save credentials (OS keychain or 0600 fallback).
              unpair
                  Remove locally stored credentials from the OS keychain and credentials.json.
              run [--home <config-dir>]
                  Connect outbound to /hubs/node and serve local device_* tools under policy.json.
              status
                  Show pairing, token custody, policy posture, and live daemon connection status.
              policy [show | init | set-files <off|ask|allow-in-roots> | set-shell <off|ask|allow> | set-screen <off|ask|allow> | set-cua <off|ask|lease> | set-cua-lease-minutes <1-15> | allow-cua-app <name> | disallow-cua-app <name> | deny-cua-app <name> | undeny-cua-app <name> | add-root <path> | remove-root <path> | allow-env <name> | disallow-env <name> | set-prompts <on|off>]
                  Inspect or update ~/.config/meshstead-node/policy.json (0600).
              cua <doctor|revoke>
                  Verify cua-driver MCP health (`doctor`) or immediately revoke any active CUA desktop control lease (`revoke`).
              mcp <list|presets|add|remove|set-posture|doctor|revoke>
                  Configure, diagnose (e.g. Blender Doctor), and manage local application MCP servers.
              approve [list | <id> [--deny]]
                  List or approve/deny pending local approval requests on a running daemon.
              service <install|uninstall|status> [--binary <path>] [--print-only]
                  Install, inspect, or remove the background user service (systemd --user, launchd, or Windows Scheduled Task).
            """);
    }

    private static async Task<int> PairAsync(NodeStorage storage, string[] args)
    {
        string? serverUrl = null;
        string? code = null;
        string? name = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--code" or "-c" && i + 1 < args.Length)
            {
                code = args[++i];
            }
            else if (arg is "--name" or "-n" && i + 1 < args.Length)
            {
                name = args[++i];
            }
            else if (!arg.StartsWith('-') && serverUrl is null)
            {
                serverUrl = arg;
            }
            else
            {
                Console.Error.WriteLine($"Unexpected argument '{arg}'.");
                return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(code))
        {
            Console.Error.WriteLine("Usage: meshstead-node pair <server-url> --code <MSN-XXXX-YYYY> [--name <device-name>]");
            return 2;
        }

        var outcome = await NodePairClient.ExchangeAsync(serverUrl, code, name).ConfigureAwait(false);
        if (!outcome.Ok || outcome.Credentials is null)
        {
            Console.Error.WriteLine(outcome.Error ?? "Pairing failed.");
            return 1;
        }

        var credentials = outcome.Credentials;
        storage.SaveCredentials(credentials);
        if (!File.Exists(storage.PolicyPath))
            storage.SavePolicyConfig(new NodePolicyConfig());

        Console.WriteLine($"Paired device '{credentials.DeviceName}' ({credentials.DeviceId}) with {credentials.ServerUrl}.");
        var custodyNote = storage.LastTokenStorage switch
        {
            "keychain" => $"Token stored in OS keychain; metadata saved to {storage.CredentialsPath} (mode 0600).",
            "dpapi" => $"Token protected via Windows DPAPI in {storage.CredentialsPath}.",
            _ => $"Credentials saved to {storage.CredentialsPath} (mode 0600).",
        };
        Console.WriteLine(custodyNote);
        Console.WriteLine("Start the daemon with: meshstead-node run");
        Console.WriteLine("Or install as a background service: meshstead-node service install");
        return 0;
    }

    private static int Unpair(NodeStorage storage)
    {
        if (!storage.DeleteCredentials(out var err))
        {
            Console.Error.WriteLine(err ?? "Could not delete local credentials.");
            return 1;
        }
        Console.WriteLine("Removed local credentials (revoke the device in Settings -> Devices to invalidate its token server-side).");
        return 0;
    }

    private static async Task<int> RunAsync(NodeStorage storage, string[] args)
    {
        var uiBridge = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--home" && i + 1 < args.Length)
            {
                storage = new NodeStorage(configDir: args[++i], keychain: NodeKeychain.CreateDefault());
            }
            else if (args[i] == "--ui-bridge")
            {
                uiBridge = true;
            }
            else
            {
                Console.Error.WriteLine($"Unexpected argument '{args[i]}'.");
                return 2;
            }
        }

        if (uiBridge)
        {
            using var bridgeCts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                bridgeCts.Cancel();
            };
            await using var host = new NodeUiBridgeHost(storage);
            return await host.RunAsync(bridgeCts.Token).ConfigureAwait(false);
        }

        var credentials = storage.LoadCredentials(out var credErr);
        if (credErr is not null)
        {
            Console.Error.WriteLine(credErr);
            return 1;
        }
        if (credentials is null)
        {
            Console.Error.WriteLine("This machine is not paired yet. Run `meshstead-node pair <url> --code <MSN-...>` first.");
            return 1;
        }

        var policy = storage.LoadImmutablePolicy(out var policyWarn);
        if (policyWarn is not null)
            Console.Error.WriteLine($"WARNING: {policyWarn} Running fail-closed (files: Off, shell: Off, screen: Off, cua: Off).");

        var nativePrompts = policy.NativePrompts ? new NativePromptLauncher() : null;
        var approvals = new LocalApprovalQueue(
            nativePromptHandler: nativePrompts is not null ? nativePrompts.PromptAsync : null);
        var cuaLeaseManager = new NodeCuaLeaseManager();
        var mcpLeaseManager = new NodeMcpLeaseManager();
        var policyHolder = new NodePolicyHolder(policy);
        await using var cuaDriver = new CuaDriverMcpClient(
            policyHolder,
            log: msg => Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {msg}"));
        await using var mcpManager = new NodeMcpManager(
            policyHolder,
            log: msg => Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {msg}"));
        await mcpManager.DiscoverAllAsync(CancellationToken.None).ConfigureAwait(false);
        var executor = new NodeFileToolExecutor(
            policyHolder,
            approvals,
            credentials.DeviceName,
            credentials.Token,
            prompt =>
            {
                Console.WriteLine();
                Console.WriteLine($"[APPROVAL REQUIRED] id={prompt.ApprovalId} tool={prompt.Tool} agent={prompt.AgentName ?? "agent"}");
                Console.WriteLine($"  {prompt.Summary}");
                if (!string.IsNullOrWhiteSpace(prompt.Detail))
                    Console.WriteLine($"  {prompt.Detail.Replace("\n", "\n  ", StringComparison.Ordinal)}");
                Console.WriteLine($"  Approve with: meshstead-node approve {prompt.ApprovalId}");
                Console.WriteLine($"  Deny with:    meshstead-node approve {prompt.ApprovalId} --deny");
            },
            cuaLeaseManager: cuaLeaseManager,
            cuaDriver: cuaDriver,
            mcpLeaseManager: mcpLeaseManager,
            mcpManager: mcpManager);

        var client = new SignalRNodeClient(
            credentials,
            policyHolder,
            executor,
            log: msg => Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {msg}"),
            cuaLeaseManager: cuaLeaseManager,
            mcpLeaseManager: mcpLeaseManager,
            mcpManager: mcpManager);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await using var control = new LocalControlServer(
            storage.ControlSocketPath,
            () => client.GetStatus(approvals.PendingCount),
            approvals,
            cuaLeaseManager,
            mcpLeaseManager);
        try
        {
            storage.EnsureConfigDir();
            control.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: local control socket unavailable: {ex.Message}");
        }

        await client.RunForeverAsync(cts.Token).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> StatusAsync(NodeStorage storage)
    {
        var creds = storage.LoadCredentials(out var credErr);
        if (credErr is not null)
        {
            Console.Error.WriteLine(credErr);
            return 1;
        }
        if (creds is null)
        {
            Console.WriteLine("Status: not paired.");
            return 0;
        }

        var live = await LocalControlServer.SendCommandAsync(
            storage.ControlSocketPath,
            new NodeControlCommand("status")).ConfigureAwait(false);

        if (live?.Ok == true && live.Status is { } s)
        {
            Console.WriteLine($"Device:    {s.DeviceName} ({s.DeviceId})");
            Console.WriteLine($"Server:    {s.ServerUrl}");
            Console.WriteLine($"Token:     {creds.TokenStorage ?? storage.LastTokenStorage}");
            Console.WriteLine($"Daemon:    running ({s.State})");
            Console.WriteLine($"Policy:    files={s.Posture.Files}, shell={s.Posture.Shell}, screen={s.Posture.Screen}, cua={s.Posture.Cua}, allowedRoots={s.Posture.AllowedRootCount}");
            if (s.CuaLeaseExpiresAt is { } leaseExp)
                Console.WriteLine($"CUA Lease: active until {leaseExp.ToLocalTime():HH:mm:ss}");
            Console.WriteLine($"Pending:   {s.PendingApprovals} approval(s)");
            if (!string.IsNullOrWhiteSpace(s.LastError))
                Console.WriteLine($"LastError: {s.LastError}");
            return 0;
        }

        var policy = storage.LoadImmutablePolicy(out var warn);
        Console.WriteLine($"Device:    {creds.DeviceName} ({creds.DeviceId})");
        Console.WriteLine($"Server:    {creds.ServerUrl}");
        Console.WriteLine($"Token:     {creds.TokenStorage ?? storage.LastTokenStorage}");
        Console.WriteLine("Daemon:    not running");
        Console.WriteLine($"Policy:    files={policy.FilesPosture}, shell={policy.ShellPosture}, screen={policy.ScreenPosture}, cua={policy.CuaPosture}, allowedRoots={policy.AllowedRoots.Count}");
        if (warn is not null)
            Console.WriteLine($"Warning:   {warn}");
        return 0;
    }

    private static int Policy(NodeStorage storage, string[] args)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "show";
        if (sub == "init")
        {
            var cfg = new NodePolicyConfig();
            storage.SavePolicyConfig(cfg);
            Console.WriteLine($"Initialized {storage.PolicyPath} (mode 0600).");
            return 0;
        }

        var current = storage.LoadPolicyConfig(out var err);
        if (err is not null)
        {
            Console.Error.WriteLine(err);
            return 1;
        }

        switch (sub)
        {
            case "show":
                Console.WriteLine(JsonSerializer.Serialize(current, NodeProtocolJsonContext.Indented.NodePolicyConfig));
                return 0;

            case "set-files":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy set-files <off|ask|allow-in-roots>");
                    return 2;
                }
                switch (args[1].ToLowerInvariant())
                {
                    case "off":
                        current.Files = NodeFilesPosture.Off;
                        break;
                    case "ask":
                        current.Files = NodeFilesPosture.Ask;
                        break;
                    case "allow-in-roots":
                    case "allowinroots":
                        current.Files = NodeFilesPosture.AllowInRoots;
                        break;
                    default:
                        Console.Error.WriteLine($"Invalid files posture '{args[1]}'. Expected off, ask, or allow-in-roots.");
                        return 2;
                }
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Updated files policy to {current.Files}. Restart `meshstead-node run` to apply.");
                return 0;

            case "set-shell":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy set-shell <off|ask|allow>");
                    return 2;
                }
                switch (args[1].ToLowerInvariant())
                {
                    case "off":
                        current.Shell = NodeShellPosture.Off;
                        break;
                    case "ask":
                        current.Shell = NodeShellPosture.Ask;
                        break;
                    case "allow":
                        current.Shell = NodeShellPosture.Allow;
                        break;
                    default:
                        Console.Error.WriteLine($"Invalid shell posture '{args[1]}'. Expected off, ask, or allow.");
                        return 2;
                }
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Updated shell policy to {current.Shell}. Restart `meshstead-node run` to apply.");
                return 0;

            case "set-screen":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy set-screen <off|ask|allow>");
                    return 2;
                }
                switch (args[1].ToLowerInvariant())
                {
                    case "off":
                        current.Screen = NodeScreenPosture.Off;
                        break;
                    case "ask":
                        current.Screen = NodeScreenPosture.Ask;
                        break;
                    case "allow":
                        current.Screen = NodeScreenPosture.Allow;
                        break;
                    default:
                        Console.Error.WriteLine($"Invalid screen posture '{args[1]}'. Expected off, ask, or allow.");
                        return 2;
                }
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Updated screen policy to {current.Screen}. Restart `meshstead-node run` to apply.");
                return 0;

            case "set-cua":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy set-cua <off|ask|lease>");
                    return 2;
                }
                switch (args[1].ToLowerInvariant())
                {
                    case "off":
                        current.Cua = NodeCuaPosture.Off;
                        break;
                    case "ask":
                        current.Cua = NodeCuaPosture.Ask;
                        break;
                    case "lease":
                        current.Cua = NodeCuaPosture.Lease;
                        break;
                    default:
                        Console.Error.WriteLine($"Invalid CUA posture '{args[1]}'. Expected off, ask, or lease.");
                        return 2;
                }
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Updated CUA policy to {current.Cua}. Restart `meshstead-node run` to apply.");
                return 0;

            case "set-cua-lease-minutes":
                if (args.Length < 2
                    || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var leaseMins)
                    || leaseMins < NodeLimits.MinCuaLeaseMinutes
                    || leaseMins > NodeLimits.MaxCuaLeaseMinutes)
                {
                    Console.Error.WriteLine($"Usage: meshstead-node policy set-cua-lease-minutes <{NodeLimits.MinCuaLeaseMinutes}-{NodeLimits.MaxCuaLeaseMinutes}>");
                    return 2;
                }
                current.CuaLeaseMinutes = leaseMins;
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Updated CUA lease duration to {current.CuaLeaseMinutes} minute(s). Restart `meshstead-node run` to apply.");
                return 0;

            case "allow-cua-app":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy allow-cua-app <name>");
                    return 2;
                }
                var allowApp = args[1].Trim();
                if (NodePolicy.IsHardBlockedCuaApp(allowApp))
                {
                    Console.Error.WriteLine($"Application '{allowApp}' is permanently blocked for security and cannot be added to cuaAllowedApps.");
                    return 2;
                }
                if (!current.CuaAllowedApps.Contains(allowApp, StringComparer.OrdinalIgnoreCase))
                    current.CuaAllowedApps.Add(allowApp);
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Added allowed CUA app: {allowApp}. Restart `meshstead-node run` to apply.");
                return 0;

            case "disallow-cua-app":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy disallow-cua-app <name>");
                    return 2;
                }
                var disallowApp = args[1].Trim();
                var removedAllowApp = current.CuaAllowedApps.RemoveAll(a => string.Equals(a, disallowApp, StringComparison.OrdinalIgnoreCase));
                storage.SavePolicyConfig(current);
                Console.WriteLine(removedAllowApp > 0
                    ? $"Removed allowed CUA app: {disallowApp}. Restart `meshstead-node run` to apply."
                    : $"CUA app not in allowlist: {disallowApp}.");
                return 0;

            case "deny-cua-app":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy deny-cua-app <name>");
                    return 2;
                }
                var denyApp = args[1].Trim();
                if (!current.CuaDeniedApps.Contains(denyApp, StringComparer.OrdinalIgnoreCase))
                    current.CuaDeniedApps.Add(denyApp);
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Added denied CUA app: {denyApp}. Restart `meshstead-node run` to apply.");
                return 0;

            case "undeny-cua-app":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy undeny-cua-app <name>");
                    return 2;
                }
                var undenyApp = args[1].Trim();
                var removedDenyApp = current.CuaDeniedApps.RemoveAll(a => string.Equals(a, undenyApp, StringComparison.OrdinalIgnoreCase));
                storage.SavePolicyConfig(current);
                Console.WriteLine(removedDenyApp > 0
                    ? $"Removed denied CUA app: {undenyApp}. Restart `meshstead-node run` to apply."
                    : $"CUA app not in denylist: {undenyApp}.");
                return 0;

            case "allow-env":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy allow-env <ENV_NAME>");
                    return 2;
                }
                var envName = args[1].Trim();
                if (NodeEnvironmentFilter.IsHardBlocked(envName))
                {
                    Console.Error.WriteLine($"Environment variable '{envName}' is permanently blocked for security.");
                    return 2;
                }
                if (!current.AllowedEnv.Contains(envName, StringComparer.Ordinal))
                    current.AllowedEnv.Add(envName);
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Added allowed env variable: {envName}. Restart `meshstead-node run` to apply.");
                return 0;

            case "disallow-env":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy disallow-env <ENV_NAME>");
                    return 2;
                }
                var removedEnv = current.AllowedEnv.RemoveAll(e => string.Equals(e, args[1].Trim(), StringComparison.Ordinal));
                storage.SavePolicyConfig(current);
                Console.WriteLine(removedEnv > 0
                    ? $"Removed allowed env variable: {args[1].Trim()}. Restart `meshstead-node run` to apply."
                    : $"Env variable not in allowlist: {args[1].Trim()}.");
                return 0;

            case "set-prompts":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy set-prompts <on|off>");
                    return 2;
                }
                current.NativePrompts = args[1].ToLowerInvariant() switch
                {
                    "on" or "true" => true,
                    "off" or "false" => false,
                    _ => current.NativePrompts,
                };
                if (args[1].ToLowerInvariant() is not ("on" or "true" or "off" or "false"))
                {
                    Console.Error.WriteLine($"Invalid value '{args[1]}'. Expected on or off.");
                    return 2;
                }
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Updated native OS prompts to {(current.NativePrompts ? "on" : "off")}. Restart `meshstead-node run` to apply.");
                return 0;

            case "add-root":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy add-root <path>");
                    return 2;
                }
                if (!NodePolicy.TryValidateAllowedRoot(args[1], storage.HomeDir, out var canonical, out var rootErr))
                {
                    Console.Error.WriteLine(rootErr);
                    return 2;
                }
                if (!current.AllowInRoots.Contains(canonical, StringComparer.Ordinal))
                    current.AllowInRoots.Add(canonical);
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Added allowed root: {canonical}. Restart `meshstead-node run` to apply.");
                return 0;

            case "remove-root":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy remove-root <path>");
                    return 2;
                }
                var target = NodePolicy.CanonicalizePath(args[1], storage.HomeDir);
                var removed = current.AllowInRoots.RemoveAll(r =>
                    string.Equals(NodePolicy.CanonicalizePath(r, storage.HomeDir), target, StringComparison.Ordinal));
                storage.SavePolicyConfig(current);
                Console.WriteLine(removed > 0
                    ? $"Removed allowed root: {target}. Restart `meshstead-node run` to apply."
                    : $"Root not found: {target}.");
                return 0;

            default:
                Console.Error.WriteLine($"Unknown policy subcommand '{sub}'.");
                return 2;
        }
    }

    private static async Task<int> CuaAsync(NodeStorage storage, string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: meshstead-node cua <doctor|revoke>");
            return 2;
        }

        var sub = args[0].ToLowerInvariant();
        switch (sub)
        {
            case "doctor":
            {
                var policy = storage.LoadImmutablePolicy(out var warn);
                Console.WriteLine($"CUA posture:       {policy.CuaPosture}");
                Console.WriteLine($"CUA lease minutes: {policy.CuaLeaseMinutes}");
                Console.WriteLine($"Allowed apps:      {(policy.CuaAllowedApps.Count == 0 ? "(all non-blocked)" : string.Join(", ", policy.CuaAllowedApps))}");
                Console.WriteLine($"Denied apps:       {(policy.CuaDeniedApps.Count == 0 ? "(none beyond built-in sensitive apps)" : string.Join(", ", policy.CuaDeniedApps))}");
                if (warn is not null)
                    Console.WriteLine($"Policy warning:    {warn}");

                var discovered = CuaDriverMcpClient.DiscoverDriverPath(policy.CuaDriverPath);
                if (string.IsNullOrWhiteSpace(discovered))
                {
                    Console.Error.WriteLine("Driver:            NOT FOUND");
                    Console.Error.WriteLine("Install cua-driver:");
                    Console.Error.WriteLine("  macOS / Linux: curl -fsSL https://cua.ai/driver/install.sh | sh");
                    Console.Error.WriteLine("  Windows:       irm https://cua.ai/driver/install.ps1 | iex");
                    return 1;
                }

                Console.WriteLine($"Driver:            {discovered}");
                await using var client = new CuaDriverMcpClient(policy);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(NodeLimits.CuaCallTimeoutSeconds));
                var report = await client.RunDoctorAsync(cts.Token).ConfigureAwait(false);
                Console.WriteLine($"MCP health:        {(report.Healthy ? "OK" : "FAILED")} — {report.Message}");
                if (report.DiscoveredTools.Count > 0)
                    Console.WriteLine($"MCP tools:         {string.Join(", ", report.DiscoveredTools)}");

                if (report.Healthy && policy.CuaPosture == NodeCuaPosture.Off)
                    Console.WriteLine("Next step:         meshstead-node policy set-cua lease (or ask)");

                return report.Healthy ? 0 : 1;
            }

            case "revoke":
            {
                var reply = await LocalControlServer.SendCommandAsync(
                    storage.ControlSocketPath,
                    new NodeControlCommand("revoke-cua")).ConfigureAwait(false);
                if (reply is null)
                {
                    Console.Error.WriteLine("No running meshstead-node daemon found.");
                    return 1;
                }
                Console.WriteLine(reply.Message ?? (reply.Ok ? "OK" : "Failed"));
                return reply.Ok ? 0 : 1;
            }

            default:
                Console.Error.WriteLine($"Unknown cua subcommand '{sub}'. Expected doctor or revoke.");
                return 2;
        }
    }

    private static async Task<int> McpAsync(NodeStorage storage, string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: meshstead-node mcp <list|presets|add|remove|set-posture|doctor|revoke>");
            return 2;
        }

        var sub = args[0].ToLowerInvariant();
        var rest = args[1..];
        var current = storage.LoadPolicyConfig(out var loadErr);
        if (loadErr is not null)
        {
            Console.Error.WriteLine(loadErr);
            return 1;
        }

        switch (sub)
        {
            case "presets":
                foreach (var preset in LocalMcpPresets.All)
                {
                    var badge = preset.Featured ? " [featured]" : "";
                    var target = preset.Transport == NodeLocalMcpTransport.Http
                        ? "http (loopback)"
                        : $"{preset.Command ?? "<command>"} {string.Join(' ', preset.Args)}".Trim();
                    Console.WriteLine($"{preset.Id,-10} {preset.Name}{badge} ({preset.DefaultPosture}, {target})");
                    Console.WriteLine($"           {preset.Description}");
                }
                return 0;

            case "list":
                if (current.LocalMcpServers.Count == 0)
                {
                    Console.WriteLine("No local app MCP servers configured. Add one with: meshstead-node mcp add blender");
                    return 0;
                }
                foreach (var srv in current.LocalMcpServers)
                {
                    var target = srv.Transport == NodeLocalMcpTransport.Http
                        ? srv.Url ?? "(no url)"
                        : $"{srv.Command} {string.Join(' ', srv.Args)}".Trim();
                    Console.WriteLine($"{srv.Slug,-14} {srv.Name,-18} posture={srv.Posture} lease={srv.LeaseMinutes}m visionOnly={srv.VisionOnly} ({target})");
                }
                return 0;

            case "add":
            {
                string? presetOrSlug = null;
                string? slugOverride = null;
                string? nameOverride = null;
                string? commandOverride = null;
                string? urlOverride = null;
                var extraArgs = new List<string>();
                NodeLocalMcpPosture? postureOverride = null;

                for (var i = 0; i < rest.Length; i++)
                {
                    var arg = rest[i];
                    if (arg == "--slug" && i + 1 < rest.Length) slugOverride = rest[++i];
                    else if (arg == "--name" && i + 1 < rest.Length) nameOverride = rest[++i];
                    else if (arg == "--command" && i + 1 < rest.Length) commandOverride = rest[++i];
                    else if (arg == "--url" && i + 1 < rest.Length) urlOverride = rest[++i];
                    else if (arg == "--arg" && i + 1 < rest.Length) extraArgs.Add(rest[++i]);
                    else if (arg == "--posture" && i + 1 < rest.Length && Enum.TryParse<NodeLocalMcpPosture>(rest[++i], true, out var parsedP)) postureOverride = parsedP;
                    else if (!arg.StartsWith('-') && presetOrSlug is null) presetOrSlug = arg;
                }

                LocalMcpServerConfig cfg;
                if (presetOrSlug is not null && LocalMcpPresets.Find(presetOrSlug) is { } preset)
                {
                    cfg = preset.ToConfig(slugOverride);
                }
                else
                {
                    var slug = (slugOverride ?? presetOrSlug)?.Trim().ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(slug))
                    {
                        Console.Error.WriteLine("Usage: meshstead-node mcp add <preset-id> [--slug <slug>] | --slug <slug> --command <cmd> [--arg <arg>] | --url <loopback-url>");
                        return 2;
                    }
                    cfg = new LocalMcpServerConfig
                    {
                        Slug = slug,
                        Name = nameOverride ?? slug,
                        Transport = !string.IsNullOrWhiteSpace(urlOverride) ? NodeLocalMcpTransport.Http : NodeLocalMcpTransport.Stdio,
                    };
                }

                if (!string.IsNullOrWhiteSpace(nameOverride)) cfg.Name = nameOverride.Trim();
                if (!string.IsNullOrWhiteSpace(commandOverride)) { cfg.Command = commandOverride.Trim(); cfg.Transport = NodeLocalMcpTransport.Stdio; }
                if (extraArgs.Count > 0) cfg.Args = extraArgs;
                if (!string.IsNullOrWhiteSpace(urlOverride)) { cfg.Url = urlOverride.Trim(); cfg.Transport = NodeLocalMcpTransport.Http; }
                if (postureOverride is { } p) cfg.Posture = p;

                if (cfg.Transport == NodeLocalMcpTransport.Http && !NodePolicy.TryValidateLocalMcpHttpUrl(cfg.Url, allowLan: false, out _, out var urlErr))
                {
                    Console.Error.WriteLine(urlErr);
                    return 2;
                }
                if (cfg.Transport == NodeLocalMcpTransport.Stdio && string.IsNullOrWhiteSpace(cfg.Command))
                {
                    Console.Error.WriteLine($"Stdio MCP server '{cfg.Slug}' requires --command.");
                    return 2;
                }

                current.LocalMcpServers.RemoveAll(s => string.Equals(s.Slug, cfg.Slug, StringComparison.OrdinalIgnoreCase));
                current.LocalMcpServers.Add(cfg);
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Saved local MCP server '{cfg.Name}' ({cfg.Slug}, posture={cfg.Posture}).");
                return 0;
            }

            case "remove":
            {
                if (rest.Length == 0)
                {
                    Console.Error.WriteLine("Usage: meshstead-node mcp remove <slug>");
                    return 2;
                }
                var slug = rest[0].Trim();
                var count = current.LocalMcpServers.RemoveAll(s => string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase));
                if (count == 0)
                {
                    Console.Error.WriteLine($"Local MCP server '{slug}' not found.");
                    return 1;
                }
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Removed local MCP server '{slug}'.");
                return 0;
            }

            case "set-posture":
            {
                if (rest.Length < 2 || !Enum.TryParse<NodeLocalMcpPosture>(rest[1], true, out var nextPosture))
                {
                    Console.Error.WriteLine("Usage: meshstead-node mcp set-posture <slug> <off|ask|lease|allow>");
                    return 2;
                }
                var srv = current.LocalMcpServers.FirstOrDefault(s => string.Equals(s.Slug, rest[0].Trim(), StringComparison.OrdinalIgnoreCase));
                if (srv is null)
                {
                    Console.Error.WriteLine($"Local MCP server '{rest[0]}' not found.");
                    return 1;
                }
                srv.Posture = nextPosture;
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Updated '{srv.Slug}' posture to {nextPosture}.");
                return 0;
            }

            case "doctor":
            {
                var targetSlug = rest.Length > 0 ? rest[0].Trim() : null;
                var targets = targetSlug is null
                    ? current.LocalMcpServers
                    : current.LocalMcpServers.Where(s => string.Equals(s.Slug, targetSlug, StringComparison.OrdinalIgnoreCase)).ToList();

                if (targets.Count == 0)
                {
                    if (string.Equals(targetSlug, "blender", StringComparison.OrdinalIgnoreCase))
                    {
                        targets = [LocalMcpPresets.Blender.ToConfig()];
                    }
                    else
                    {
                        Console.Error.WriteLine("No matching local MCP server configured. Run `meshstead-node mcp add blender` or pass `blender`.");
                        return 1;
                    }
                }

                var allHealthy = true;
                foreach (var srv in targets)
                {
                    Console.WriteLine($"=== Local MCP Doctor: {srv.Name} ({srv.Slug}) ===");
                    var report = await NodeMcpDoctor.RunAsync(srv).ConfigureAwait(false);
                    foreach (var check in report.Checks)
                        Console.WriteLine($"  [{(check.Ok ? "OK" : "FAIL")}] {check.Name}: {check.Detail}");
                    if (report.DiscoveredTools.Count > 0)
                        Console.WriteLine($"  Tools ({report.DiscoveredTools.Count}): {string.Join(", ", report.DiscoveredTools)}");
                    if (!report.Healthy)
                        allHealthy = false;
                }
                return allHealthy ? 0 : 1;
            }

            case "revoke":
            {
                var slug = rest.Length > 0 ? rest[0].Trim() : null;
                var reply = await LocalControlServer.SendCommandAsync(
                    storage.ControlSocketPath,
                    new NodeControlCommand("revoke-mcp", ApprovalId: slug)).ConfigureAwait(false);
                if (reply is null)
                {
                    Console.WriteLine("Daemon is not running (no active local MCP leases).");
                    return 0;
                }
                Console.WriteLine(reply.Message ?? "Local MCP lease(s) revoked.");
                return reply.Ok ? 0 : 1;
            }

            default:
                Console.Error.WriteLine($"Unknown mcp subcommand '{sub}'.");
                return 2;
        }
    }

    private static async Task<int> ApproveAsync(NodeStorage storage, string[] args)
    {
        if (args.Length == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            var reply = await LocalControlServer.SendCommandAsync(
                storage.ControlSocketPath,
                new NodeControlCommand("list-approvals")).ConfigureAwait(false);
            if (reply is null)
            {
                Console.Error.WriteLine("No running meshstead-node daemon found.");
                return 1;
            }
            var list = reply.PendingApprovals ?? [];
            if (list.Count == 0)
            {
                Console.WriteLine("No pending approvals.");
                return 0;
            }
            foreach (var p in list)
                Console.WriteLine($"{p.ApprovalId}  [{p.Tool}]  {p.Summary}  (expires {p.ExpiresAt:HH:mm:ss})");
            return 0;
        }

        string? approvalId = null;
        var deny = false;
        foreach (var arg in args)
        {
            if (arg is "--deny" or "-d") deny = true;
            else if (approvalId is null) approvalId = arg;
        }

        var decision = deny ? NodeApprovalDecision.Deny : NodeApprovalDecision.AllowOnce;
        var res = await LocalControlServer.SendCommandAsync(
            storage.ControlSocketPath,
            new NodeControlCommand("decide", approvalId, decision)).ConfigureAwait(false);
        if (res is null)
        {
            Console.Error.WriteLine("No running meshstead-node daemon found.");
            return 1;
        }
        Console.WriteLine(res.Message ?? (res.Ok ? "OK" : "Failed"));
        return res.Ok ? 0 : 1;
    }

    private static int Service(NodeStorage storage, string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: meshstead-node service <install|uninstall|status> [--binary <path>] [--print-only]");
            return 2;
        }

        var action = args[0].ToLowerInvariant();
        string? binaryPath = null;
        var printOnly = false;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is "--binary" or "-b" && i + 1 < args.Length)
                binaryPath = args[++i];
            else if (args[i] == "--print-only")
                printOnly = true;
            else
            {
                Console.Error.WriteLine($"Unexpected argument '{args[i]}'.");
                return 2;
            }
        }

        var manager = new NodeServiceManager(homeDir: storage.HomeDir);
        var customHome = Environment.GetEnvironmentVariable("MESHSTEAD_NODE_HOME");

        switch (action)
        {
            case "install":
                var exe = string.IsNullOrWhiteSpace(binaryPath)
                    ? Environment.ProcessPath
                    : Path.GetFullPath(binaryPath);
                if (string.IsNullOrWhiteSpace(exe))
                {
                    Console.Error.WriteLine("Could not determine the meshstead-node executable path; pass --binary <path>.");
                    return 1;
                }
                var installRes = manager.Install(exe, customHome, printOnly);
                if (printOnly && installRes.RenderedManifest is not null)
                {
                    Console.WriteLine(installRes.RenderedManifest);
                    return 0;
                }
                if (!installRes.Ok)
                {
                    Console.Error.WriteLine(installRes.Message);
                    return 1;
                }
                Console.WriteLine(installRes.Message);
                return 0;

            case "uninstall":
                var uninstallRes = manager.Uninstall();
                if (!uninstallRes.Ok)
                {
                    Console.Error.WriteLine(uninstallRes.Message);
                    return 1;
                }
                Console.WriteLine(uninstallRes.Message);
                return 0;

            case "status":
                var status = manager.GetStatus();
                Console.WriteLine($"Service:   {status.Summary}");
                if (!string.IsNullOrWhiteSpace(status.ManifestPath))
                    Console.WriteLine($"Manifest:  {status.ManifestPath}");
                return status.Installed ? 0 : 1;

            default:
                Console.Error.WriteLine($"Unknown service subcommand '{action}'. Expected install, uninstall, or status.");
                return 2;
        }
    }
}
