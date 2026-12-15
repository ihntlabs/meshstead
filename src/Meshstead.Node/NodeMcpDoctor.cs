using System.Net.Sockets;
using System.Runtime.InteropServices;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

public sealed record NodeMcpDoctorReport(
    string Slug,
    bool Healthy,
    string Message,
    IReadOnlyList<McpDoctorCheck> Checks,
    IReadOnlyList<string> DiscoveredTools);

/// <summary>
/// Diagnostic runner for local app MCP servers (including dedicated Blender Doctor checks:
/// <c>uvx</c>, Blender binary, <c>127.0.0.1:9876</c> TCP listener, and live MCP <c>initialize</c> + <c>tools/list</c>).
/// </summary>
public static class NodeMcpDoctor
{
    public static async Task<NodeMcpDoctorReport> RunAsync(
        LocalMcpServerConfig server,
        NodeMcpManager? manager = null,
        CancellationToken ct = default)
    {
        var checks = new List<McpDoctorCheck>();
        var discoveredTools = new List<string>();
        var isBlender = string.Equals(server.Preset, "blender", StringComparison.OrdinalIgnoreCase)
            || string.Equals(server.Slug, "blender", StringComparison.OrdinalIgnoreCase);

        if (server.Transport == NodeLocalMcpTransport.Stdio)
        {
            var cmd = server.Command?.Trim();
            var cmdPath = string.IsNullOrWhiteSpace(cmd) ? null : FindExecutableOnPath(cmd);
            checks.Add(cmdPath is not null
                ? new McpDoctorCheck($"Command ({cmd})", true, $"Found at {cmdPath}")
                : new McpDoctorCheck($"Command ({cmd ?? "missing"})", false,
                    isBlender
                        ? "uvx not found on PATH. Install uv (https://docs.astral.sh/uv/) so `uvx blender-mcp` can run."
                        : $"Executable '{cmd}' was not found on PATH."));
        }
        else
        {
            var validUrl = NodePolicy.TryValidateLocalMcpHttpUrl(server.Url, allowLan: false, out var uri, out var urlErr);
            checks.Add(validUrl
                ? new McpDoctorCheck("HTTP endpoint", true, $"Loopback URL {uri}")
                : new McpDoctorCheck("HTTP endpoint", false, urlErr ?? "Invalid loopback URL."));
        }

        if (isBlender)
        {
            var blenderBin = FindBlenderBinary();
            checks.Add(blenderBin is not null
                ? new McpDoctorCheck("Blender binary", true, $"Detected at {blenderBin}")
                : new McpDoctorCheck("Blender binary", false, "Blender executable not detected in standard install paths or PATH. Install Blender 4.0+ and enable the blender-mcp addon."));

            var host = server.Env.TryGetValue("BLENDER_HOST", out var h) && !string.IsNullOrWhiteSpace(h) ? h.Trim() : "127.0.0.1";
            var port = server.Env.TryGetValue("BLENDER_PORT", out var p) && int.TryParse(p, out var parsedPort) ? parsedPort : 9876;
            var tcpOk = await CanConnectTcpAsync(host, port, ct).ConfigureAwait(false);
            checks.Add(tcpOk
                ? new McpDoctorCheck($"Blender addon ({host}:{port})", true, $"Listening on {host}:{port}.")
                : new McpDoctorCheck($"Blender addon ({host}:{port})", false,
                    $"Nothing is listening on {host}:{port}. Open Blender → Edit → Preferences → Add-ons → enable 'Blender MCP' → click 'Connect to Claude/MCP' in the 3D Viewport sidebar (N)."));
        }

        // Live MCP initialize + tools/list
        try
        {
            if (manager is not null)
            {
                await manager.RefreshAsync(server.Slug, ct).ConfigureAwait(false);
                var advertised = manager.GetAdvertisedServers()
                    .FirstOrDefault(s => string.Equals(s.Slug, server.Slug, StringComparison.OrdinalIgnoreCase));
                if (advertised is { Healthy: true, Tools: { Count: > 0 } tools })
                {
                    discoveredTools.AddRange(tools.Select(t => t.RemoteName));
                    checks.Add(new McpDoctorCheck("MCP initialize + tools/list", true, $"Discovered {tools.Count} tool(s)."));
                }
                else if (advertised is { Healthy: true })
                {
                    checks.Add(new McpDoctorCheck("MCP initialize + tools/list", true, "Connected (0 tools advertised; check DisabledTools/AllowedTools or server state)."));
                }
                else
                {
                    checks.Add(new McpDoctorCheck("MCP initialize + tools/list", false, advertised?.Error ?? "Failed to initialize MCP server."));
                }
            }
            else
            {
                await using var tempManager = new NodeMcpManager(new NodePolicyHolder(NodePolicy.Create(new NodePolicyConfig
                {
                    LocalMcpServers = [server],
                })));
                await tempManager.RefreshAsync(server.Slug, ct).ConfigureAwait(false);
                var advertised = tempManager.GetAdvertisedServers().FirstOrDefault();
                if (advertised is { Healthy: true })
                {
                    var tools = advertised.Tools ?? [];
                    discoveredTools.AddRange(tools.Select(t => t.RemoteName));
                    checks.Add(new McpDoctorCheck("MCP initialize + tools/list", true, $"Discovered {tools.Count} tool(s)."));
                }
                else
                {
                    checks.Add(new McpDoctorCheck("MCP initialize + tools/list", false, advertised?.Error ?? "Failed to initialize MCP server."));
                }
            }
        }
        catch (Exception ex)
        {
            checks.Add(new McpDoctorCheck("MCP initialize + tools/list", false, NodeSecretScrubber.Scrub(ex.Message, server.AuthToken)));
        }

        var healthy = checks.All(c => c.Ok);
        var summary = healthy
            ? $"{server.Name} is ready ({discoveredTools.Count} tool(s) discovered)."
            : string.Join(" | ", checks.Where(c => !c.Ok).Select(c => $"{c.Name}: {c.Detail}"));

        return new NodeMcpDoctorReport(server.Slug, healthy, summary, checks, discoveredTools);
    }

    private static async Task<bool> CanConnectTcpAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            await tcp.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string? FindExecutableOnPath(string command)
    {
        if (Path.IsPathRooted(command))
            return File.Exists(command) ? command : null;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        var exts = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? (Environment.GetEnvironmentVariable("PATHEXT")?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? [".EXE", ".CMD", ".BAT"])
            : [string.Empty];

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim(), command + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    internal static string? FindBlenderBinary()
    {
        if (FindExecutableOnPath("blender") is { } onPath)
            return onPath;

        var candidates = new List<string>();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            candidates.Add("/Applications/Blender.app/Contents/MacOS/Blender");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var foundation = Path.Combine(pf, "Blender Foundation");
            if (Directory.Exists(foundation))
            {
                try
                {
                    foreach (var dir in Directory.GetDirectories(foundation, "Blender *").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                        candidates.Add(Path.Combine(dir, "blender.exe"));
                }
                catch { }
            }
        }
        else
        {
            candidates.Add("/usr/bin/blender");
            candidates.Add("/usr/local/bin/blender");
            candidates.Add("/snap/bin/blender");
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}
