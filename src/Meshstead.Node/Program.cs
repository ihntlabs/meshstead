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
              policy [show | init | set-files <off|ask|allow-in-roots> | set-shell <off|ask|allow> | set-screen <off|ask|allow> | add-root <path> | remove-root <path> | allow-env <name> | disallow-env <name> | set-prompts <on|off>]
                  Inspect or update ~/.config/meshstead-node/policy.json (0600).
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

        if (!Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            Console.Error.WriteLine("Server URL must be an absolute http:// or https:// address.");
            return 2;
        }

        var exchangeUri = new Uri(uri.ToString().TrimEnd('/') + "/api/node/pair/exchange");
        var payload = new NodePairExchangeRequest(
            code.Trim(),
            string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim(),
            RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString(),
            SignalRNodeClient.ClientVersion);

        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, NodeProtocolJsonContext.Default.NodePairExchangeRequest);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(exchangeUri, content).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not reach {exchangeUri}: {ex.Message}");
            return 1;
        }

        var respBytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"Pairing failed ({(int)response.StatusCode}): {Encoding.UTF8.GetString(respBytes)}");
            return 1;
        }

        var exchanged = JsonSerializer.Deserialize(respBytes, NodeProtocolJsonContext.Default.NodePairExchangeResponse);
        if (exchanged is null || string.IsNullOrWhiteSpace(exchanged.Token))
        {
            Console.Error.WriteLine("Server returned an invalid pairing response.");
            return 1;
        }

        var normalizedServer = uri.ToString().TrimEnd('/');
        var credentials = new NodeCredentials(
            normalizedServer,
            string.IsNullOrWhiteSpace(exchanged.HubPath) ? NodeLimits.HubPath : exchanged.HubPath,
            exchanged.DeviceId,
            exchanged.DeviceName,
            exchanged.Token,
            exchanged.TokenPrefix,
            DateTimeOffset.UtcNow);

        storage.SaveCredentials(credentials);
        if (!File.Exists(storage.PolicyPath))
            storage.SavePolicyConfig(new NodePolicyConfig());

        Console.WriteLine($"Paired device '{credentials.DeviceName}' ({credentials.DeviceId}) with {normalizedServer}.");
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
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--home" && i + 1 < args.Length)
            {
                storage = new NodeStorage(configDir: args[++i], keychain: NodeKeychain.CreateDefault());
            }
            else
            {
                Console.Error.WriteLine($"Unexpected argument '{args[i]}'.");
                return 2;
            }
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
            Console.Error.WriteLine($"WARNING: {policyWarn} Running fail-closed (files: Off, shell: Off, screen: Off).");

        var nativePrompts = policy.NativePrompts ? new NativePromptLauncher() : null;
        var approvals = new LocalApprovalQueue(
            nativePromptHandler: nativePrompts is not null ? nativePrompts.PromptAsync : null);
        var executor = new NodeFileToolExecutor(
            policy,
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
            });

        var client = new SignalRNodeClient(
            credentials,
            policy,
            executor,
            log: msg => Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {msg}"));

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await using var control = new LocalControlServer(
            storage.ControlSocketPath,
            () => client.GetStatus(approvals.PendingCount),
            approvals);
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
            Console.WriteLine($"Policy:    files={s.Posture.Files}, shell={s.Posture.Shell}, screen={s.Posture.Screen}, allowedRoots={s.Posture.AllowedRootCount}");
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
        Console.WriteLine($"Policy:    files={policy.FilesPosture}, shell={policy.ShellPosture}, screen={policy.ScreenPosture}, allowedRoots={policy.AllowedRoots.Count}");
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
