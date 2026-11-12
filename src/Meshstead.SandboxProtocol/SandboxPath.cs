namespace Meshstead.Sandbox.Protocol;

public static class SandboxPath
{
    public const int MaxLength = 512;
    public const int MaxSegment = 255;

    /// <summary>What a path too long for the check here, or for the filesystem, is told.</summary>
    public const string TooLong = "The path is too long.";

    /// <summary>A path inside the workspace, '/'-separated and relative. False, with why, for anything else.</summary>
    public static bool TryNormalize(string? path, out string normalized, out string error)
    {
        normalized = null!;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(path))
        {
            normalized = ".";
            return true;
        }

        if (path.Length > MaxLength)
        {
            error = TooLong;
            return false;
        }

        if (path[0] == '/' || path[0] == '~')
        {
            error = "The path must be inside the workspace: give it without a leading slash.";
            return false;
        }

        foreach (var ch in path)
        {
            if (ch == '\\' || ch == '\0' || ch < 0x20)
            {
                error = "The path has a character that isn't allowed.";
                return false;
            }
        }

        var segments = new List<string>();
        foreach (var raw in path.Split('/'))
        {
            if (raw.Length == 0 || raw == ".")
                continue;

            if (raw == "..")
            {
                error = "The path can't go above the workspace.";
                return false;
            }

            if (raw[0] == '-')
            {
                error = "The path can't start with a dash.";
                return false;
            }

            if (raw.Length > MaxSegment)
            {
                error = TooLong;
                return false;
            }

            segments.Add(raw);
        }

        normalized = segments.Count == 0 ? "." : string.Join('/', segments);
        return true;
    }
}
