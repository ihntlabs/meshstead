using System.Globalization;

namespace Meshstead.Apps;

/// <summary>
/// Configurable per-app SQLite and file/photo storage limits (<c>Meshstead:Apps:*</c>).
/// Read once at startup and checked by <see cref="Validate"/>, so an out-of-range value stops
/// the host from starting instead of surfacing on the first app write.
/// </summary>
public sealed class AppStorageSettings
{
    /// <summary>The configuration section these settings are read from.</summary>
    public const string Section = "Meshstead:Apps";

    /// <summary>Default SQLite page size (4 KiB).</summary>
    public const int SqlitePageSizeBytes = 4_096;

    /// <summary>Default maximum isolated SQLite database size per app (256 MiB).</summary>
    public const long DefaultMaxDatabaseBytes = 256L * 1024 * 1024;

    /// <summary>Default maximum single uploaded file size per app (15 MiB).</summary>
    public const int DefaultMaxFileBytes = 15 * 1024 * 1024;

    /// <summary>Default maximum number of stored files per app (250).</summary>
    public const int DefaultMaxFilesPerApp = 250;

    /// <summary>Default maximum total stored file bytes per app (500 MiB).</summary>
    public const long DefaultMaxTotalFileBytesPerApp = 500L * 1024 * 1024;

    public const long MaxDatabaseBytesMin = 1L * 1024 * 1024;
    public const long MaxDatabaseBytesCeiling = 4L * 1024 * 1024 * 1024;
    public const int MaxFileBytesMin = 64 * 1024;
    public const int MaxFileBytesCeiling = 50 * 1024 * 1024;
    public const int MaxFilesPerAppMin = 1;
    public const int MaxFilesPerAppCeiling = 10_000;
    public const long MaxTotalFileBytesPerAppCeiling = 50L * 1024 * 1024 * 1024;

    /// <summary>Kestrel request body cap covering base64-encoded payloads up to <see cref="MaxFileBytesCeiling"/> plus JSON overhead.</summary>
    public const long MaxUploadRequestBodyBytes = (((long)MaxFileBytesCeiling + 2) / 3) * 4 + 65_536;

    /// <summary>Maximum isolated SQLite database size per app, in bytes (default 256 MiB).</summary>
    public long MaxDatabaseBytes { get; set; } = DefaultMaxDatabaseBytes;

    /// <summary>Maximum size of one uploaded app file, in bytes (default 15 MiB).</summary>
    public int MaxFileBytes { get; set; } = DefaultMaxFileBytes;

    /// <summary>Maximum number of stored files per app (default 250).</summary>
    public int MaxFilesPerApp { get; set; } = DefaultMaxFilesPerApp;

    /// <summary>Maximum total stored file bytes per app (default 500 MiB).</summary>
    public long MaxTotalFileBytesPerApp { get; set; } = DefaultMaxTotalFileBytesPerApp;

    /// <summary>SQLite <c>PRAGMA max_page_count</c> derived from <see cref="MaxDatabaseBytes"/>.</summary>
    public int MaxDatabasePages => (int)Math.Max(1, MaxDatabaseBytes / SqlitePageSizeBytes);

    /// <summary>Maximum base64 string length accepted for one uploaded file.</summary>
    public int MaxBase64FileLength => (int)((((long)MaxFileBytes + 2) / 3) * 4 + 4);

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/>, naming the setting, when any limit is outside its supported range.
    /// </summary>
    public void Validate()
    {
        if (MaxDatabaseBytes < MaxDatabaseBytesMin || MaxDatabaseBytes > MaxDatabaseBytesCeiling)
        {
            throw new InvalidOperationException(
                $"{Section}:{nameof(MaxDatabaseBytes)} must be between {MaxDatabaseBytesMin} and {MaxDatabaseBytesCeiling} bytes.");
        }

        if (MaxFileBytes < MaxFileBytesMin || MaxFileBytes > MaxFileBytesCeiling)
        {
            throw new InvalidOperationException(
                $"{Section}:{nameof(MaxFileBytes)} must be between {MaxFileBytesMin} and {MaxFileBytesCeiling} bytes.");
        }

        if (MaxFilesPerApp < MaxFilesPerAppMin || MaxFilesPerApp > MaxFilesPerAppCeiling)
        {
            throw new InvalidOperationException(
                $"{Section}:{nameof(MaxFilesPerApp)} must be between {MaxFilesPerAppMin} and {MaxFilesPerAppCeiling}.");
        }

        if (MaxTotalFileBytesPerApp < MaxFileBytes || MaxTotalFileBytesPerApp > MaxTotalFileBytesPerAppCeiling)
        {
            throw new InvalidOperationException(
                $"{Section}:{nameof(MaxTotalFileBytesPerApp)} must be between {MaxFileBytes} and {MaxTotalFileBytesPerAppCeiling} bytes.");
        }
    }

    /// <summary>Formats a byte count using binary units (GiB, MiB, KiB, B) with invariant culture.</summary>
    public static string FormatBytes(long bytes)
    {
        const long gib = 1024L * 1024 * 1024;
        const long mib = 1024L * 1024;
        const long kib = 1024L;

        if (bytes >= gib)
            return FormatUnit(bytes, gib, "GiB");
        if (bytes >= mib)
            return FormatUnit(bytes, mib, "MiB");
        if (bytes >= kib)
            return FormatUnit(bytes, kib, "KiB");
        return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
    }

    private static string FormatUnit(long bytes, long unit, string suffix)
    {
        if (bytes % unit == 0)
            return $"{(bytes / unit).ToString(CultureInfo.InvariantCulture)} {suffix}";
        return $"{(bytes / (double)unit).ToString("0.#", CultureInfo.InvariantCulture)} {suffix}";
    }
}
