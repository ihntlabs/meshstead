using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Tools;

/// <summary>
/// A workspace's stable, opaque name on the wire for grouping: the first 16 hex digits of SHA-256 of its key. The files panel's
/// workspace list and the checkpoints list both carry it, so a chat's undo points can be shown per workspace (T13's history list)
/// without the key, and without the panel's per-turn reference, which moves as new turns land.
/// </summary>
public static class WorkspaceGroup
{
    public static string Of(string workspaceKey) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(workspaceKey)))[..16];
}
