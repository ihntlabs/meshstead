using System.Globalization;

namespace Meshstead.Artifacts;

/// <summary>A file's size in the words a person uses for it.</summary>
public static class FileSizes
{
    /// <summary>
    /// Under 1,024 bytes, the bytes (<c>500 bytes</c>); under 1 MiB, whole KB rounded down (<c>84 KB</c>); otherwise MB with
    /// one decimal (<c>3.2 MB</c>). Always the invariant culture, so the text is the same on every host.
    /// </summary>
    public static string Text(long bytes) => bytes switch
    {
        < 1_024 => $"{bytes.ToString(CultureInfo.InvariantCulture)} bytes",
        < 1_048_576 => $"{(bytes / 1_024).ToString(CultureInfo.InvariantCulture)} KB",
        _ => $"{(bytes / 1_048_576.0).ToString("0.0", CultureInfo.InvariantCulture)} MB",
    };
}
