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
            "bridge" => await BridgeAsync(storage, rest).ConfigureAwait(false),
            "cua" => await CuaAsync(storage, rest).ConfigureAwait(false),
            "mcp" => await McpAsync(storage, rest).ConfigureAwait(false),
            "agent" => await AgentAsync(storage, rest).ConfigureAwait(false),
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
              pair <server-url> --code <MSN-XXXX-YYYY> [--name <device-name>] [--profile <personal|lan-bridge|workspace-host>]
                  Exchange a one-time pairing code and save credentials (OS keychain or 0600 fallback).
              unpair
                  Remove locally stored credentials from the OS keychain and credentials.json.
              run [--home <config-dir>] [--profile <personal|lan-bridge|workspace-host>] [--clone] [--ui-bridge]
                  Connect outbound to /hubs/node and serve local device_*, workspace, ACP, or LAN bridge tools under policy.json.
                  Pass --clone (or MESHSTEAD_NODE_CLONE_ONLY=1) to isolate all workspaces into local git clones under ~/.local/share/meshstead-node/clones/.
              status
                  Show pairing, token custody, policy posture, and live daemon connection status.
              policy [show | init | set-files <off|ask|allow-in-roots> | set-shell <off|ask|allow> | set-screen <off|ask|allow> | set-cua <off|ask|lease> | set-cua-lease-minutes <1-15> | set-posture <scrubbed|dev-toolchain|unconfined> [--allow-ssh-sock true|false] | allow-cua-app <name> | disallow-cua-app <name> | deny-cua-app <name> | undeny-cua-app <name> | add-root <alias> <path> | remove-root <alias|path> | list-roots | allow-env <name> | disallow-env <name> | set-prompts <on|off>]
                  Inspect or update ~/.config/meshstead-node/policy.json (0600).
              bridge <init | set-ha <url> [--token <tok> | --token-env <ENV>] [--read-only <on|off>] | add-mcp <slug> (--http <url> | --stdio <cmd>) | remove-mcp <slug> | doctor>
                  Configure and diagnose Home Assistant and LAN MCP servers for --profile lan-bridge.
              cua <doctor|revoke>
                  Verify cua-driver MCP health (`doctor`) or immediately revoke any active CUA desktop control lease (`revoke`).
              mcp <list|presets|add|remove|set-posture|doctor|revoke>
                  Configure, diagnose (e.g. Blender Doctor), and manage local application MCP servers.
              agent <add|remove|list|doctor>
                  Configure and diagnose bridged external ACP CLI agents (claude-code, hermes, codex, gemini-cli, opencode, copilot, custom).
              approve [list | <id> [--deny]]
                  List or approve/deny pending local approval requests on a running daemon.
              service <install|uninstall|status> [--binary <path>] [--profile <personal|lan-bridge|workspace-host>] [--print-only]
                  Install, inspect, or remove the background user service (systemd --user, launchd, or Windows Scheduled Task).
            """);
    }

    private static async Task<int> PairAsync(NodeStorage storage, string[] args)
    {
        string? serverUrl = null;
        string? code = null;
        string? name = null;
        var profile = NodeDeviceProfile.Personal;
        var allowInsecureHttp = false;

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
            else if (arg is "--profile" && i + 1 < args.Length)
            {
                if (!TryParseProfile(args[++i], out profile))
                {
                    Console.Error.WriteLine("Invalid --profile. Expected 'personal', 'lan-bridge', or 'workspace-host'.");
                    return 2;
                }
            }
            else if (arg is "--insecure-http")
            {
                allowInsecureHttp = true;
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
            Console.Error.WriteLine("Usage: meshstead-node pair <server-url> --code <MSN-XXXX-YYYY> [--name <device-name>] [--profile <personal|lan-bridge|workspace-host>] [--insecure-http]");
            return 2;
        }

        var outcome = await NodePairClient.ExchangeAsync(serverUrl, code, name, allowInsecureHttp).ConfigureAwait(false);
        if (!outcome.Ok || outcome.Credentials is null)
        {
            Console.Error.WriteLine(outcome.Error ?? "Pairing failed.");
            return 1;
        }

        var credentials = outcome.Credentials;
        storage.SaveCredentials(credentials);
        if (!File.Exists(storage.PolicyPath))
        {
            var initial = CreateInitialPolicyConfig(profile);
            storage.SavePolicyConfig(initial);
        }
        else if (profile == NodeDeviceProfile.LanBridge)
        {
            var existing = storage.LoadPolicyConfig(out _);
            existing.Profile = NodeDeviceProfile.LanBridge;
            existing.Files = NodeFilesPosture.Off;
            existing.Shell = NodeShellPosture.Off;
            existing.Screen = NodeScreenPosture.Off;
            existing.Cua = NodeCuaPosture.Off;
            existing.LanBridge ??= new LanBridgePolicyConfig();
            storage.SavePolicyConfig(existing);
        }
        else if (profile == NodeDeviceProfile.WorkspaceHost)
        {
            var existing = storage.LoadPolicyConfig(out _);
            existing.Profile = NodeDeviceProfile.WorkspaceHost;
            existing.Files = NodeFilesPosture.Off;
            existing.Shell = NodeShellPosture.Off;
            existing.Screen = NodeScreenPosture.Off;
            existing.Cua = NodeCuaPosture.Off;
            existing.AllowInRoots = [];
            existing.LocalMcpServers = [];
            existing.LanBridge = null;
            existing.NativePrompts = false;
            storage.SavePolicyConfig(existing);
        }

        var profileLabel = profile switch
        {
            NodeDeviceProfile.LanBridge => "LAN bridge",
            NodeDeviceProfile.WorkspaceHost => "workspace host",
            _ => "device",
        };
        Console.WriteLine($"Paired {profileLabel} '{credentials.DeviceName}' ({credentials.DeviceId}) with {credentials.ServerUrl}.");
        var custodyNote = storage.LastTokenStorage switch
        {
            "keychain" => $"Token stored in OS keychain; metadata saved to {storage.CredentialsPath} (mode 0600).",
            "dpapi" => $"Token protected via Windows DPAPI in {storage.CredentialsPath}.",
            _ => $"Credentials saved to {storage.CredentialsPath} (mode 0600).",
        };
        Console.WriteLine(custodyNote);
        if (profile == NodeDeviceProfile.LanBridge)
        {
            Console.WriteLine("Configure Home Assistant: meshstead-node bridge set-ha <ha-url> --token <long-lived-token>");
            Console.WriteLine("Start the bridge with:    meshstead-node run --profile lan-bridge");
            Console.WriteLine("Or install as a service:  meshstead-node service install --profile lan-bridge");
        }
        else if (profile == NodeDeviceProfile.WorkspaceHost)
        {
            Console.WriteLine("Add a workspace root:     meshstead-node policy add-root <alias> <path>");
            Console.WriteLine("Add a shared ACP agent:   meshstead-node agent add <preset>");
            Console.WriteLine("Start the host with:      meshstead-node run --profile workspace-host");
            Console.WriteLine("Or install as a service:  meshstead-node service install --profile workspace-host");
        }
        else
        {
            Console.WriteLine("Start the daemon with: meshstead-node run");
            Console.WriteLine("Or install as a background service: meshstead-node service install");
        }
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
        var forceCloneOnly = IsTruthyEnv(Environment.GetEnvironmentVariable("MESHSTEAD_NODE_CLONE_ONLY"));
        NodeDeviceProfile? requestedProfile = null;
        if (Environment.GetEnvironmentVariable("MESHSTEAD_NODE_PROFILE") is { Length: > 0 } envProf
            && TryParseProfile(envProf, out var parsedEnvProf))
        {
            requestedProfile = parsedEnvProf;
        }

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--home" && i + 1 < args.Length)
            {
                storage = new NodeStorage(configDir: args[++i], keychain: NodeKeychain.CreateDefault());
            }
            else if (args[i] == "--profile" && i + 1 < args.Length)
            {
                if (!TryParseProfile(args[++i], out var p))
                {
                    Console.Error.WriteLine("Invalid --profile. Expected 'personal', 'lan-bridge', or 'workspace-host'.");
                    return 2;
                }
                requestedProfile = p;
            }
            else if (args[i] == "--clone")
            {
                forceCloneOnly = true;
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
            var envUrl = Environment.GetEnvironmentVariable("MESHSTEAD_NODE_SERVER_URL");
            var envCode = Environment.GetEnvironmentVariable("MESHSTEAD_NODE_PAIR_CODE");
            if (!string.IsNullOrWhiteSpace(envUrl) && !string.IsNullOrWhiteSpace(envCode))
            {
                var envName = Environment.GetEnvironmentVariable("MESHSTEAD_BRIDGE_NAME");
                var envInsecure = Environment.GetEnvironmentVariable("MESHSTEAD_NODE_INSECURE_HTTP");
                var allowInsecure = string.Equals(envInsecure, "1", StringComparison.Ordinal)
                    || string.Equals(envInsecure, "true", StringComparison.OrdinalIgnoreCase);
                var pairOutcome = await NodePairClient.ExchangeAsync(envUrl.Trim(), envCode.Trim(), envName, allowInsecure).ConfigureAwait(false);
                if (!pairOutcome.Ok || pairOutcome.Credentials is null)
                {
                    Console.Error.WriteLine(pairOutcome.Error ?? "Environment-driven pairing failed.");
                    return 1;
                }
                credentials = pairOutcome.Credentials;
                storage.SaveCredentials(credentials);
                if (!File.Exists(storage.PolicyPath))
                {
                    var bootProfile = requestedProfile ?? NodeDeviceProfile.LanBridge;
                    storage.SavePolicyConfig(CreateInitialPolicyConfig(bootProfile));
                }
                Console.WriteLine($"Bootstrapped pairing for '{credentials.DeviceName}' ({credentials.DeviceId}) from environment.");
            }
            else
            {
                Console.Error.WriteLine("This machine is not paired yet. Run `meshstead-node pair <url> --code <MSN-...>` first.");
                return 1;
            }
        }

        var policy = storage.LoadImmutablePolicy(out var policyWarn);
        if (policyWarn is not null)
            Console.Error.WriteLine($"WARNING: {policyWarn} Running fail-closed (files: Off, shell: Off, screen: Off, cua: Off).");

        if (requestedProfile == NodeDeviceProfile.LanBridge && policy.Profile != NodeDeviceProfile.LanBridge)
        {
            var cfg = storage.LoadPolicyConfig(out _);
            cfg.Profile = NodeDeviceProfile.LanBridge;
            cfg.Files = NodeFilesPosture.Off;
            cfg.Shell = NodeShellPosture.Off;
            cfg.Screen = NodeScreenPosture.Off;
            cfg.Cua = NodeCuaPosture.Off;
            cfg.LanBridge ??= new LanBridgePolicyConfig();
            policy = NodePolicy.Create(cfg, storage.HomeDir, storage.ConfigDir);
        }
        else if (requestedProfile == NodeDeviceProfile.WorkspaceHost && policy.Profile != NodeDeviceProfile.WorkspaceHost)
        {
            var cfg = storage.LoadPolicyConfig(out _);
            cfg.Profile = NodeDeviceProfile.WorkspaceHost;
            policy = NodePolicy.Create(cfg, storage.HomeDir, storage.ConfigDir);
        }

        if (forceCloneOnly && policy.Profile != NodeDeviceProfile.LanBridge)
        {
            if (!policy.CloneOnly && policyWarn is null)
            {
                var cfg = storage.LoadPolicyConfig(out _);
                if (requestedProfile == NodeDeviceProfile.WorkspaceHost)
                    cfg.Profile = NodeDeviceProfile.WorkspaceHost;
                cfg.CloneOnly = true;
                policy = NodePolicy.Create(cfg, storage.HomeDir, storage.ConfigDir);
            }

            Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] Isolation posture: --clone (CloneOnly=true, AllowGitClones={policy.AllowGitClones}). Direct and worktree workspace accesses are hard-refused.");
            if (!policy.AllowGitClones)
                Console.Error.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] WARNING: --clone is active but allowGitClones=false in policy.json; all workspace calls will be refused.");
        }
        else if (policy.CloneOnly)
        {
            Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] Isolation posture: --clone (CloneOnly=true, AllowGitClones={policy.AllowGitClones}). Direct and worktree workspace accesses are hard-refused.");
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var nativePrompts = policy.Profile == NodeDeviceProfile.Personal && policy.NativePrompts
            ? new NativePromptLauncher()
            : null;
        var approvals = new LocalApprovalQueue(
            nativePromptHandler: nativePrompts is not null ? nativePrompts.PromptAsync : null);
        var cuaLeaseManager = new NodeCuaLeaseManager();
        var mcpLeaseManager = new NodeMcpLeaseManager();
        var policyHolder = new NodePolicyHolder(policy);

        NodeLanBridgeRunner? lanBridgeRunner = null;
        CuaDriverMcpClient? cuaDriver = null;
        NodeMcpManager? mcpManager = null;
        NodeWorkspaceExecutor? workspaceExecutor = null;
        NodeAcpRunner? acpRunner = null;

        Action<NodeApprovalPrompt> printLocalApproval = prompt =>
        {
            Console.WriteLine();
            Console.WriteLine($"[APPROVAL REQUIRED] id={prompt.ApprovalId} tool={prompt.Tool} agent={prompt.AgentName ?? "agent"}");
            Console.WriteLine($"  {prompt.Summary}");
            if (!string.IsNullOrWhiteSpace(prompt.Detail))
                Console.WriteLine($"  {prompt.Detail.Replace("\n", "\n  ", StringComparison.Ordinal)}");
            Console.WriteLine($"  Approve with: meshstead-node approve {prompt.ApprovalId}");
            Console.WriteLine($"  Deny with:    meshstead-node approve {prompt.ApprovalId} --deny");
        };

        if (policy.Profile == NodeDeviceProfile.LanBridge)
        {
            lanBridgeRunner = new NodeLanBridgeRunner(
                policy,
                storage,
                log: msg => Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {msg}"),
                extraSecrets: [credentials.Token]);
            await lanBridgeRunner.ProbeAsync(cts.Token).ConfigureAwait(false);
        }
        else if (policy.Profile == NodeDeviceProfile.WorkspaceHost)
        {
            workspaceExecutor = new NodeWorkspaceExecutor(
                policyHolder,
                ownToken: credentials.Token);
            acpRunner = new NodeAcpRunner(
                policyHolder,
                workspaceExecutor: workspaceExecutor,
                approvals: approvals,
                deviceName: credentials.DeviceName,
                ownToken: credentials.Token,
                onLocalPrompt: printLocalApproval);
        }
        else
        {
            cuaDriver = new CuaDriverMcpClient(
                policyHolder,
                log: msg => Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {msg}"));
            mcpManager = new NodeMcpManager(
                policyHolder,
                log: msg => Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {msg}"));
            workspaceExecutor = new NodeWorkspaceExecutor(
                policyHolder,
                ownToken: credentials.Token);
            acpRunner = new NodeAcpRunner(
                policyHolder,
                workspaceExecutor: workspaceExecutor,
                approvals: approvals,
                deviceName: credentials.DeviceName,
                ownToken: credentials.Token,
                onLocalPrompt: printLocalApproval);
            await mcpManager.DiscoverAllAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await using var _cuaDispose = cuaDriver;
        await using var _mcpDispose = mcpManager;
        await using var _acpDispose = acpRunner;
        await using var _wsDispose = workspaceExecutor;
        await using var _bridgeDispose = lanBridgeRunner;
        var executor = new NodeFileToolExecutor(
            policyHolder,
            approvals,
            credentials.DeviceName,
            credentials.Token,
            printLocalApproval,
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
            mcpManager: mcpManager,
            lanBridgeRunner: lanBridgeRunner,
            workspaceExecutor: workspaceExecutor,
            acpRunner: acpRunner);

        using var policyWatcher = StartPolicyWatcher(storage, policyHolder, client, forceCloneOnly, cts.Token);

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
            var localPolicy = storage.LoadImmutablePolicy(out _);
            Console.WriteLine($"Device:    {s.DeviceName} ({s.DeviceId})");
            Console.WriteLine($"Profile:   {s.Profile}");
            Console.WriteLine($"Server:    {s.ServerUrl}");
            Console.WriteLine($"Token:     {creds.TokenStorage ?? storage.LastTokenStorage}");
            Console.WriteLine($"Daemon:    running ({s.State})");
            Console.WriteLine($"Policy:    files={s.Posture.Files}, shell={s.Posture.Shell}, screen={s.Posture.Screen}, cua={s.Posture.Cua}, allowedRoots={s.Posture.AllowedRootCount}");
            PrintWorkspaceStatus(localPolicy);
            if (s.CuaLeaseExpiresAt is { } leaseExp)
                Console.WriteLine($"CUA Lease: active until {leaseExp.ToLocalTime():HH:mm:ss}");
            Console.WriteLine($"Pending:   {s.PendingApprovals} approval(s)");
            if (!string.IsNullOrWhiteSpace(s.LastError))
                Console.WriteLine($"LastError: {s.LastError}");
            return 0;
        }

        var policy = storage.LoadImmutablePolicy(out var warn);
        Console.WriteLine($"Device:    {creds.DeviceName} ({creds.DeviceId})");
        Console.WriteLine($"Profile:   {policy.Profile}");
        Console.WriteLine($"Server:    {creds.ServerUrl}");
        Console.WriteLine($"Token:     {creds.TokenStorage ?? storage.LastTokenStorage}");
        Console.WriteLine("Daemon:    not running");
        Console.WriteLine($"Policy:    files={policy.FilesPosture}, shell={policy.ShellPosture}, screen={policy.ScreenPosture}, cua={policy.CuaPosture}, allowedRoots={policy.AllowedRoots.Count}");
        PrintWorkspaceStatus(policy);
        if (warn is not null)
            Console.WriteLine($"Warning:   {warn}");
        return 0;
    }

    private static void PrintWorkspaceStatus(NodePolicy policy)
    {
        Console.WriteLine($"Workspace: posture={policy.WorkspacePosture}, clones={policy.AllowGitClones}, cloneOnly={policy.CloneOnly}, worktrees={policy.AllowGitWorktrees}, sshSock={policy.AllowSshAuthSock}, roots={policy.WorkspaceRoots.Count}");
        foreach (var root in policy.WorkspaceRoots)
        {
            if (NodePolicy.TryValidateWorkspaceRoot(root.Path, policy.ConfigDir, policy.HomeDir, out var canonical, out var isGit, out var err))
            {
                var leaf = Path.GetFileName(canonical.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                Console.WriteLine($"  root {root.Alias,-16} {(isGit ? "[git]" : "[dir]")} {leaf}");
            }
            else
            {
                Console.WriteLine($"  root {root.Alias,-16} [invalid] {err}");
            }
        }
        Console.WriteLine($"ACP Agents: {policy.AcpAgents.Count}");
        foreach (var ag in policy.AcpAgents)
            Console.WriteLine($"  agent {ag.Slug,-18} [{ag.Preset}] {ag.DisplayName}{(ag.DefaultRootAlias is null ? "" : $" (root={ag.DefaultRootAlias})")}");
    }

    internal static async Task<int> AgentAsync(NodeStorage storage, string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: meshstead-node agent <add|remove|list|doctor>");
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
            case "list":
                if (current.AcpAgents.Count == 0)
                {
                    Console.WriteLine("No bridged ACP agents configured. Add one with: meshstead-node agent add claude-code");
                    return 0;
                }
                foreach (var ag in current.AcpAgents)
                {
                    var cmdDesc = NodeAcpPresets.TryResolveCommand(ag, out var c, out var a, out _)
                        ? $"{c} {string.Join(' ', a)}".Trim()
                        : "(invalid)";
                    Console.WriteLine($"{ag.Slug,-21} {ag.DisplayName,-18} preset={ag.Preset,-11} root={ag.DefaultRootAlias ?? "-"} ({cmdDesc})");
                }
                return 0;

            case "add":
            {
                string? target = null;
                string? presetOverride = null;
                string? displayName = null;
                string? rootAlias = null;
                string? customCommand = null;
                var customArgs = new List<string>();

                for (var i = 0; i < rest.Length; i++)
                {
                    var arg = rest[i];
                    if (arg == "--preset" && i + 1 < rest.Length) presetOverride = rest[++i];
                    else if (arg == "--name" && i + 1 < rest.Length) displayName = rest[++i];
                    else if (arg == "--root" && i + 1 < rest.Length) rootAlias = rest[++i];
                    else if (arg == "--command" && i + 1 < rest.Length) customCommand = rest[++i];
                    else if (arg == "--arg" && i + 1 < rest.Length) customArgs.Add(rest[++i]);
                    else if (!arg.StartsWith('-') && target is null) target = arg;
                    else
                    {
                        Console.Error.WriteLine($"Unexpected argument '{arg}'.");
                        return 2;
                    }
                }

                if (string.IsNullOrWhiteSpace(target))
                {
                    Console.Error.WriteLine("Usage: meshstead-node agent add <preset|slug> [--preset <kind>] [--name \"<Display Name>\"] [--root <rootAlias>] [--command <exe> --arg <v>...]");
                    return 2;
                }

                if (!NodeAcpSlug.TryNormalize(target, out var slug))
                {
                    Console.Error.WriteLine($"Invalid agent slug '{target}'. Expected lowercase letters, digits, and hyphens (1..{NodeAcpSlug.MaxLength} chars).");
                    return 2;
                }

                var presetKind = !string.IsNullOrWhiteSpace(presetOverride)
                    ? presetOverride.Trim().ToLowerInvariant()
                    : (NodeAcpPresets.Find(slug)?.Kind ?? (!string.IsNullOrWhiteSpace(customCommand) ? NodeAcpPresetKind.Custom : ""));

                var preset = NodeAcpPresets.Find(presetKind);
                if (preset is null)
                {
                    Console.Error.WriteLine($"Unknown ACP preset '{presetKind}'. Valid presets: {string.Join(", ", NodeAcpPresets.All.Select(p => p.Kind))}.");
                    return 2;
                }

                if (string.Equals(preset.Kind, NodeAcpPresetKind.Custom, StringComparison.Ordinal) && string.IsNullOrWhiteSpace(customCommand))
                {
                    Console.Error.WriteLine("Custom ACP agents require --command <exe>.");
                    return 2;
                }

                if (!string.Equals(preset.Kind, NodeAcpPresetKind.Custom, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(customCommand))
                {
                    Console.Error.WriteLine("--command/--arg are only valid with --preset custom.");
                    return 2;
                }

                string? normalizedRoot = null;
                if (!string.IsNullOrWhiteSpace(rootAlias))
                {
                    if (!NodeWorkspaceAlias.TryNormalize(rootAlias, out var nr))
                    {
                        Console.Error.WriteLine($"Invalid workspace root alias '{rootAlias}'.");
                        return 2;
                    }
                    if (!current.WorkspaceRoots.Any(r => string.Equals(r.Alias, nr, StringComparison.OrdinalIgnoreCase)))
                    {
                        Console.Error.WriteLine($"Workspace root alias '{nr}' is not configured. Add it first with: meshstead-node policy add-root {nr} <path>");
                        return 2;
                    }
                    normalizedRoot = nr;
                }

                var existingIdx = current.AcpAgents.FindIndex(a => string.Equals(a.Slug, slug, StringComparison.OrdinalIgnoreCase));
                if (existingIdx < 0 && current.AcpAgents.Count >= NodeLimits.MaxAcpAgents)
                {
                    Console.Error.WriteLine($"Maximum of {NodeLimits.MaxAcpAgents} ACP agents reached.");
                    return 2;
                }

                var entry = new LocalAcpAgentConfig(
                    slug,
                    preset.Kind,
                    string.IsNullOrWhiteSpace(displayName) ? preset.DisplayName : displayName.Trim(),
                    normalizedRoot,
                    string.Equals(preset.Kind, NodeAcpPresetKind.Custom, StringComparison.Ordinal) ? customCommand!.Trim() : null,
                    string.Equals(preset.Kind, NodeAcpPresetKind.Custom, StringComparison.Ordinal) ? customArgs : null);

                if (existingIdx >= 0)
                    current.AcpAgents[existingIdx] = entry;
                else
                    current.AcpAgents.Add(entry);

                storage.SavePolicyConfig(current);
                Console.WriteLine($"Configured ACP agent '{entry.Slug}' ({entry.Preset}, display='{entry.DisplayName}'{(entry.DefaultRootAlias is null ? "" : $", root={entry.DefaultRootAlias}")}).");
                return 0;
            }

            case "remove":
            {
                if (rest.Length == 0)
                {
                    Console.Error.WriteLine("Usage: meshstead-node agent remove <slug>");
                    return 2;
                }
                var slug = rest[0].Trim();
                var removed = current.AcpAgents.RemoveAll(a => string.Equals(a.Slug, slug, StringComparison.OrdinalIgnoreCase));
                if (removed == 0)
                {
                    Console.Error.WriteLine($"ACP agent '{slug}' was not found.");
                    return 1;
                }
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Removed ACP agent '{slug}'.");
                return 0;
            }

            case "doctor":
            {
                var policy = storage.LoadImmutablePolicy(out var warn);
                if (warn is not null)
                    Console.Error.WriteLine($"WARNING: {warn}");

                var targets = rest.Length == 0
                    ? policy.AcpAgents.ToList()
                    : policy.AcpAgents.Where(a => string.Equals(a.Slug, rest[0].Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

                if (targets.Count == 0)
                {
                    Console.Error.WriteLine(rest.Length == 0
                        ? "No ACP agents configured."
                        : $"ACP agent '{rest[0]}' was not found.");
                    return 1;
                }

                var allHealthy = true;
                foreach (var agent in targets)
                {
                    var report = await NodeAcpDoctor.RunAsync(agent, policy).ConfigureAwait(false);
                    if (!report.Healthy)
                        allHealthy = false;
                    Console.WriteLine($"  [{report.Slug}] ({report.Preset}): {(report.Healthy ? "OK" : "ERROR")} — {report.Message}");
                }
                return allHealthy ? 0 : 1;
            }

            default:
                Console.Error.WriteLine($"Unknown agent subcommand '{sub}'. Expected add, remove, list, or doctor.");
                return 2;
        }
    }

    private static FileSystemWatcher? StartPolicyWatcher(
        NodeStorage storage,
        NodePolicyHolder policyHolder,
        SignalRNodeClient client,
        bool forceCloneOnly,
        CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(storage.ConfigDir))
                return null;

            var policyFileName = Path.GetFileName(storage.PolicyPath);
            var debounceVersion = 0;

            void TriggerReload(object _, FileSystemEventArgs e)
            {
                if (!string.Equals(e.Name, policyFileName, StringComparison.OrdinalIgnoreCase))
                    return;

                var version = Interlocked.Increment(ref debounceVersion);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(250, ct).ConfigureAwait(false);
                        if (Volatile.Read(ref debounceVersion) != version || ct.IsCancellationRequested)
                            return;

                        var next = storage.LoadImmutablePolicy(out var warn);
                        if (warn is not null)
                        {
                            Console.Error.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] Policy reload warning: {warn}");
                            return;
                        }

                        if (forceCloneOnly && next.Profile != NodeDeviceProfile.LanBridge && !next.CloneOnly)
                        {
                            var reloadCfg = storage.LoadPolicyConfig(out string? _);
                            reloadCfg.CloneOnly = true;
                            next = NodePolicy.Create(reloadCfg, storage.HomeDir, storage.ConfigDir);
                        }

                        policyHolder.Update(next);
                        if (await client.SendHelloUpdateAsync(ct).ConfigureAwait(false))
                        {
                            Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] Reloaded policy.json and updated server posture (roots={next.WorkspaceRoots.Count}, posture={next.WorkspacePosture}).");
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] Policy reload failed: {ex.Message}");
                    }
                }, CancellationToken.None);
            }

            var watcher = new FileSystemWatcher(storage.ConfigDir)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true,
            };
            watcher.Changed += TriggerReload;
            watcher.Created += TriggerReload;
            watcher.Renamed += (s, e) => TriggerReload(s, e);
            return watcher;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: policy.json watcher unavailable: {ex.Message}");
            return null;
        }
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

            case "set-posture":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy set-posture <scrubbed|dev-toolchain|unconfined> [--allow-ssh-sock true|false]");
                    return 2;
                }
                switch (args[1].Trim().ToLowerInvariant())
                {
                    case "scrubbed":
                        current.WorkspacePosture = NodeWorkspacePosture.Scrubbed;
                        break;
                    case "dev-toolchain":
                    case "devtoolchain":
                    case "dev_toolchain":
                        current.WorkspacePosture = NodeWorkspacePosture.DevToolchain;
                        break;
                    case "unconfined":
                        current.WorkspacePosture = NodeWorkspacePosture.Unconfined;
                        break;
                    default:
                        Console.Error.WriteLine($"Invalid workspace posture '{args[1]}'. Expected scrubbed, dev-toolchain, or unconfined.");
                        return 2;
                }
                for (var i = 2; i < args.Length; i++)
                {
                    if (args[i] == "--allow-ssh-sock" && i + 1 < args.Length)
                    {
                        if (!bool.TryParse(args[++i], out var allowSock))
                        {
                            Console.Error.WriteLine($"Invalid value '{args[i]}' for --allow-ssh-sock. Expected true or false.");
                            return 2;
                        }
                        current.AllowSshAuthSock = allowSock;
                    }
                    else
                    {
                        Console.Error.WriteLine($"Unexpected argument '{args[i]}'.");
                        return 2;
                    }
                }
                storage.SavePolicyConfig(current);
                Console.WriteLine($"Updated workspace posture to {current.WorkspacePosture} (allowSshAuthSock={current.AllowSshAuthSock}). Running daemon will hot-reload automatically.");
                return 0;

            case "list-roots":
                if (current.WorkspaceRoots.Count == 0 && current.AllowInRoots.Count == 0)
                {
                    Console.WriteLine("No workspace roots configured. Add one with: meshstead-node policy add-root <alias> <path>");
                    return 0;
                }
                foreach (var root in current.WorkspaceRoots)
                {
                    if (NodePolicy.TryValidateWorkspaceRoot(root.Path, storage.ConfigDir, storage.HomeDir, out var wsCanonical, out var isGit, out var wsErr))
                        Console.WriteLine($"{root.Alias,-16} {(isGit ? "[git]" : "[dir]")} {wsCanonical}");
                    else
                        Console.WriteLine($"{root.Alias,-16} [invalid] {root.Path} ({wsErr})");
                }
                if (current.AllowInRoots.Count > 0)
                {
                    Console.WriteLine("Legacy allowInRoots:");
                    foreach (var r in current.AllowInRoots)
                        Console.WriteLine($"  {r}");
                }
                return 0;

            case "add-root":
                if (args.Length >= 3)
                {
                    if (!NodeWorkspaceAlias.TryNormalize(args[1], out var alias))
                    {
                        Console.Error.WriteLine($"Invalid root alias '{args[1]}'. Must match ^[a-z0-9][a-z0-9._-]{{0,39}}$.");
                        return 2;
                    }
                    if (!NodePolicy.TryValidateWorkspaceRoot(args[2], storage.ConfigDir, storage.HomeDir, out var wsCanonical, out var isGit, out var wsErr))
                    {
                        Console.Error.WriteLine(wsErr ?? "Invalid workspace root path.");
                        return 2;
                    }
                    current.WorkspaceRoots.RemoveAll(r => string.Equals(r.Alias, alias, StringComparison.OrdinalIgnoreCase));
                    current.WorkspaceRoots.Add(new NodeWorkspaceRootConfig(alias, wsCanonical));
                    storage.SavePolicyConfig(current);
                    Console.WriteLine($"Added workspace root '{alias}' -> {wsCanonical} ({(isGit ? "git repo" : "directory")}). Running daemon will hot-reload automatically.");
                    return 0;
                }
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: meshstead-node policy add-root <alias> <path>");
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
                    Console.Error.WriteLine("Usage: meshstead-node policy remove-root <alias|path>");
                    return 2;
                }
                var removeArg = args[1].Trim();
                if (NodeWorkspaceAlias.TryNormalize(removeArg, out var removeAlias))
                {
                    var removedWs = current.WorkspaceRoots.RemoveAll(r => string.Equals(r.Alias, removeAlias, StringComparison.OrdinalIgnoreCase));
                    if (removedWs > 0)
                    {
                        storage.SavePolicyConfig(current);
                        Console.WriteLine($"Removed workspace root '{removeAlias}'. Running daemon will hot-reload automatically.");
                        return 0;
                    }
                }
                var target = NodePolicy.CanonicalizePath(removeArg, storage.HomeDir);
                var removed = current.AllowInRoots.RemoveAll(r =>
                    string.Equals(NodePolicy.CanonicalizePath(r, storage.HomeDir), target, StringComparison.Ordinal));
                storage.SavePolicyConfig(current);
                Console.WriteLine(removed > 0
                    ? $"Removed allowed root: {target}. Restart `meshstead-node run` to apply."
                    : $"Root not found: {removeArg}.");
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
            {
                Console.WriteLine($"{p.ApprovalId}  [{p.Tool}]  {p.Summary}  (expires {p.ExpiresAt:HH:mm:ss})");
                if (!string.IsNullOrWhiteSpace(p.Detail))
                    Console.WriteLine($"  {p.Detail.Replace("\n", "\n  ", StringComparison.Ordinal)}");
            }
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
        var profile = NodeDeviceProfile.Personal;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is "--binary" or "-b" && i + 1 < args.Length)
                binaryPath = args[++i];
            else if (args[i] == "--print-only")
                printOnly = true;
            else if (args[i] == "--profile" && i + 1 < args.Length)
            {
                if (!TryParseProfile(args[++i], out profile))
                {
                    Console.Error.WriteLine("Invalid --profile. Expected 'personal', 'lan-bridge', or 'workspace-host'.");
                    return 2;
                }
            }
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
                var installRes = manager.Install(exe, customHome, printOnly, lanBridge: profile == NodeDeviceProfile.LanBridge, profile: profile);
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

    internal static bool IsTruthyEnv(string? raw) =>
        raw?.Trim() is { Length: > 0 } value
        && (string.Equals(value, "1", StringComparison.Ordinal)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

    internal static bool TryParseProfile(string value, out NodeDeviceProfile profile)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "personal":
                profile = NodeDeviceProfile.Personal;
                return true;
            case "lan-bridge":
            case "lan_bridge":
            case "lanbridge":
                profile = NodeDeviceProfile.LanBridge;
                return true;
            case "workspace-host":
            case "workspace_host":
            case "workspacehost":
                profile = NodeDeviceProfile.WorkspaceHost;
                return true;
            default:
                profile = NodeDeviceProfile.Personal;
                return false;
        }
    }

    internal static NodePolicyConfig CreateInitialPolicyConfig(NodeDeviceProfile profile) => profile switch
    {
        NodeDeviceProfile.LanBridge => new NodePolicyConfig
        {
            Profile = NodeDeviceProfile.LanBridge,
            Files = NodeFilesPosture.Off,
            Shell = NodeShellPosture.Off,
            Screen = NodeScreenPosture.Off,
            Cua = NodeCuaPosture.Off,
            LanBridge = new LanBridgePolicyConfig(),
        },
        NodeDeviceProfile.WorkspaceHost => new NodePolicyConfig
        {
            Profile = NodeDeviceProfile.WorkspaceHost,
            Files = NodeFilesPosture.Off,
            Shell = NodeShellPosture.Off,
            Screen = NodeScreenPosture.Off,
            Cua = NodeCuaPosture.Off,
            AllowInRoots = [],
            LocalMcpServers = [],
            LanBridge = null,
            NativePrompts = false,
        },
        _ => new NodePolicyConfig(),
    };

    private static async Task<int> BridgeAsync(NodeStorage storage, string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: meshstead-node bridge <init|set-ha|add-mcp|remove-mcp|doctor>");
            return 2;
        }

        var sub = args[0].ToLowerInvariant();
        var rest = args[1..];
        var config = File.Exists(storage.PolicyPath)
            ? storage.LoadPolicyConfig(out _)
            : CreateInitialPolicyConfig(NodeDeviceProfile.LanBridge);

        switch (sub)
        {
            case "init":
                config.Profile = NodeDeviceProfile.LanBridge;
                config.Files = NodeFilesPosture.Off;
                config.Shell = NodeShellPosture.Off;
                config.Screen = NodeScreenPosture.Off;
                config.Cua = NodeCuaPosture.Off;
                config.LanBridge ??= new LanBridgePolicyConfig();
                storage.SavePolicyConfig(config);
                Console.WriteLine($"Initialized LAN bridge policy at {storage.PolicyPath} (mode 0600).");
                return 0;

            case "set-ha":
            {
                if (rest.Length == 0 || rest[0].StartsWith('-'))
                {
                    Console.Error.WriteLine("Usage: meshstead-node bridge set-ha <url> [--token <token> | --token-env <ENV>] [--read-only <on|off>]");
                    return 2;
                }
                var haUrl = rest[0].Trim();
                if (!NodePolicy.TryValidateLocalMcpHttpUrl(haUrl, allowLan: true, out var validated, out var urlErr) || validated is null)
                {
                    Console.Error.WriteLine(urlErr ?? "Invalid Home Assistant URL.");
                    return 2;
                }

                string? token = null;
                string? tokenEnv = null;
                bool? readOnly = null;
                for (var i = 1; i < rest.Length; i++)
                {
                    if (rest[i] == "--token" && i + 1 < rest.Length) token = rest[++i];
                    else if (rest[i] == "--token-env" && i + 1 < rest.Length) tokenEnv = rest[++i];
                    else if (rest[i] == "--read-only" && i + 1 < rest.Length)
                    {
                        var val = rest[++i].ToLowerInvariant();
                        readOnly = val is "on" or "true" or "1";
                    }
                    else
                    {
                        Console.Error.WriteLine($"Unexpected argument '{rest[i]}'.");
                        return 2;
                    }
                }

                config.Profile = NodeDeviceProfile.LanBridge;
                config.Files = NodeFilesPosture.Off;
                config.Shell = NodeShellPosture.Off;
                config.Screen = NodeScreenPosture.Off;
                config.Cua = NodeCuaPosture.Off;
                config.LanBridge ??= new LanBridgePolicyConfig();
                config.LanBridge.HomeAssistant ??= new LanBridgeHomeAssistantConfig();
                var ha = config.LanBridge.HomeAssistant;
                ha.Enabled = true;
                ha.Url = validated.ToString().TrimEnd('/');
                if (readOnly is { } ro) ha.ReadOnly = ro;
                if (!string.IsNullOrWhiteSpace(tokenEnv))
                {
                    ha.TokenEnv = tokenEnv.Trim();
                    ha.Token = null;
                }
                else if (!string.IsNullOrWhiteSpace(token))
                {
                    if (storage.Keychain.Kind != NodeKeychainKind.None
                        && storage.Keychain.TryStore(NodeLanBridgeRunner.HaTokenKeychainAccount, token.Trim(), out _, out _))
                    {
                        ha.Token = null;
                        Console.WriteLine($"Stored Home Assistant token in OS keychain ({storage.Keychain.StorageLabel}).");
                    }
                    else
                    {
                        ha.Token = token.Trim();
                    }
                }
                storage.SavePolicyConfig(config);
                Console.WriteLine($"Configured Home Assistant at {ha.Url} (read_only: {ha.ReadOnly}).");
                return 0;
            }

            case "add-mcp":
            {
                if (rest.Length == 0 || rest[0].StartsWith('-'))
                {
                    Console.Error.WriteLine("Usage: meshstead-node bridge add-mcp <slug> (--http <url> | --stdio <command>) [--name <name>] [--arg <arg>...] [--auth-header <name>] [--auth-token <token>] [--vision-only]");
                    return 2;
                }
                var slug = rest[0].Trim().ToLowerInvariant();
                string? httpUrl = null;
                string? stdioCmd = null;
                string? name = null;
                string? authHeader = null;
                string? authToken = null;
                var visionOnly = false;
                var mcpArgs = new List<string>();
                for (var i = 1; i < rest.Length; i++)
                {
                    if (rest[i] == "--http" && i + 1 < rest.Length) httpUrl = rest[++i];
                    else if (rest[i] == "--stdio" && i + 1 < rest.Length) stdioCmd = rest[++i];
                    else if (rest[i] == "--name" && i + 1 < rest.Length) name = rest[++i];
                    else if (rest[i] == "--arg" && i + 1 < rest.Length) mcpArgs.Add(rest[++i]);
                    else if (rest[i] == "--auth-header" && i + 1 < rest.Length) authHeader = rest[++i];
                    else if (rest[i] == "--auth-token" && i + 1 < rest.Length) authToken = rest[++i];
                    else if (rest[i] == "--vision-only") visionOnly = true;
                    else
                    {
                        Console.Error.WriteLine($"Unexpected argument '{rest[i]}'.");
                        return 2;
                    }
                }

                if (string.IsNullOrWhiteSpace(httpUrl) == string.IsNullOrWhiteSpace(stdioCmd))
                {
                    Console.Error.WriteLine("Specify exactly one of --http <url> or --stdio <command>.");
                    return 2;
                }

                if (!string.IsNullOrWhiteSpace(httpUrl)
                    && !NodePolicy.TryValidateLocalMcpHttpUrl(httpUrl, allowLan: true, out _, out var mcpUrlErr))
                {
                    Console.Error.WriteLine(mcpUrlErr ?? "Invalid LAN MCP URL.");
                    return 2;
                }

                config.Profile = NodeDeviceProfile.LanBridge;
                config.Files = NodeFilesPosture.Off;
                config.Shell = NodeShellPosture.Off;
                config.Screen = NodeScreenPosture.Off;
                config.Cua = NodeCuaPosture.Off;
                config.LanBridge ??= new LanBridgePolicyConfig();
                config.LanBridge.McpServers.RemoveAll(s => string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase));
                config.LanBridge.McpServers.Add(new LocalMcpServerConfig
                {
                    Slug = slug,
                    Name = string.IsNullOrWhiteSpace(name) ? slug : name.Trim(),
                    Transport = !string.IsNullOrWhiteSpace(httpUrl) ? NodeLocalMcpTransport.Http : NodeLocalMcpTransport.Stdio,
                    Url = httpUrl?.Trim(),
                    Command = stdioCmd?.Trim(),
                    Args = mcpArgs,
                    AuthHeaderName = authHeader?.Trim(),
                    AuthToken = authToken,
                    Posture = NodeLocalMcpPosture.Allow,
                    VisionOnly = visionOnly,
                });
                storage.SavePolicyConfig(config);
                Console.WriteLine($"Added LAN MCP server '{slug}' to {storage.PolicyPath}.");
                return 0;
            }

            case "remove-mcp":
            {
                if (rest.Length == 0)
                {
                    Console.Error.WriteLine("Usage: meshstead-node bridge remove-mcp <slug>");
                    return 2;
                }
                var slug = rest[0].Trim();
                var removed = config.LanBridge?.McpServers.RemoveAll(s => string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase)) ?? 0;
                if (removed == 0)
                {
                    Console.Error.WriteLine($"LAN MCP server '{slug}' was not found.");
                    return 1;
                }
                storage.SavePolicyConfig(config);
                Console.WriteLine($"Removed LAN MCP server '{slug}'.");
                return 0;
            }

            case "doctor":
            {
                var policy = storage.LoadImmutablePolicy(out var warn);
                if (warn is not null)
                    Console.Error.WriteLine($"WARNING: {warn}");

                await using var runner = new NodeLanBridgeRunner(policy, storage);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await runner.ProbeAsync(cts.Token).ConfigureAwait(false);

                Console.WriteLine($"Profile: {policy.Profile}");
                foreach (var svc in runner.AdvertisedServices)
                    Console.WriteLine($"  Service [{svc.Type}] {svc.Name}: {(svc.Healthy ? "OK" : $"ERROR ({svc.Error})")} (read_only={svc.ReadOnly})");
                foreach (var mcp in runner.AdvertisedMcpServers)
                    Console.WriteLine($"  MCP [{mcp.Slug}] {mcp.Name}: {(mcp.Healthy ? $"OK ({mcp.Tools?.Count ?? 0} tools)" : $"ERROR ({mcp.Error})")}");

                var allHealthy = runner.AdvertisedServices.All(s => s.Healthy)
                    && runner.AdvertisedMcpServers.All(m => m.Healthy);
                return allHealthy ? 0 : 1;
            }

            default:
                Console.Error.WriteLine($"Unknown bridge subcommand '{sub}'.");
                return 2;
        }
    }
}
