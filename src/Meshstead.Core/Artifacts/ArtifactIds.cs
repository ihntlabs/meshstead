using System.Security.Cryptography;

namespace Meshstead.Artifacts;

/// <summary>
/// The id of a file kept in a chat: 32 lowercase hex characters from a secure random source. It names a record and is
/// also used in a route, so <see cref="IsValid"/> is the one check that keeps anything else out of both. It is not a
/// capability: whoever holds one is still asked whether they may see the file.
/// </summary>
public static class ArtifactIds
{
    private const int Length = 32;

    /// <summary>A new random id.</summary>
    public static string New() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(Length / 2));

    /// <summary>True for exactly 32 characters of 0-9 and a-f, and for nothing else (no case, no trailing newline).</summary>
    public static bool IsValid(string? id)
    {
        if (id is null || id.Length != Length)
        {
            return false;
        }

        foreach (var c in id)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}
