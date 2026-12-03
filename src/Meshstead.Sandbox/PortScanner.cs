using System.Globalization;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// Reads listening loopback TCP ports inside a running workspace machine via procfs (<c>/proc/net/tcp</c> and
/// <c>/proc/net/tcp6</c>), filtering out the guest forwarder on <see cref="PreviewPort.ForwarderPort"/>.
/// </summary>
public static class PortScanner
{
    public static readonly IReadOnlyList<string> Argv =
        ["/bin/sh", "-c", "cat /proc/net/tcp /proc/net/tcp6 2>/dev/null || true"];

    public static IReadOnlyList<int> ParseProcNetTcp(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];
        var ports = new HashSet<int>();
        foreach (var raw in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || !line.Contains(':', StringComparison.Ordinal)) continue;
            var cols = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 4) continue;
            if (!cols[0].EndsWith(':')) continue;
            if (!string.Equals(cols[3], "0A", StringComparison.OrdinalIgnoreCase)) continue;
            var sep = cols[1].LastIndexOf(':');
            if (sep < 0 || sep + 1 >= cols[1].Length) continue;
            if (int.TryParse(cols[1].AsSpan(sep + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port)
                && PreviewPort.IsAllowed(port))
            {
                ports.Add(port);
            }
        }
        return [.. ports.Order()];
    }
}
