using System.Globalization;

namespace Meshstead.Web;

/// <summary>
/// How long backups keep what was deleted (<c>Meshstead:Backup</c>): the delete dialogs say it, and Wolverine's dead letters,
/// which may hold a tool result, expire after the same number of days so the sentence stays true.
/// </summary>
public sealed class BackupSettings
{
    public const string Section = "Meshstead:Backup";

    /// <summary>The most days the backup scripts keep (they refuse a larger number, and so make no backup at all).</summary>
    public const int MaxDays = 365;

    /// <summary>Days the nightly dumps are kept (<c>MESHSTEAD_BACKUP_DAYS</c>).</summary>
    public int Days { get; set; } = 14;

    /// <summary>An off-box copy of the backups is configured: the dialogs add that those copies are the person's to remove.</summary>
    public bool OffBox { get; set; }

    /// <summary>
    /// Reads the section. <c>OffBox</c> (or <c>LegacyOffBox</c>, the older name's) is true only for a value that parses as true: compose passes an empty string when there
    /// is no off-box copy. <c>Days</c> left out or empty is 14; anything else that is not a whole number of days from 1 to 365 (digits only) stops
    /// startup, since the dialog would otherwise state a number the backups do not keep.
    /// </summary>
    public static BackupSettings Read(IConfiguration config)
    {
        var section = config.GetSection(Section);
        // Compose passes one key for MESHSTEAD_BACKUP_OFFBOX and one for the older PORCHLIGHT_BACKUP_OFFBOX: either one is enough.
        var settings = new BackupSettings { OffBox = IsTrue(section["OffBox"]) || IsTrue(section["LegacyOffBox"]) };
        if (section["Days"] is { Length: > 0 } days)
        {
            // Digits only, as the two backup scripts read it ("+7", " 7" and a number of more than three digits are not numbers there), and no more than they keep.
            if (days.Length > 3 || !int.TryParse(days, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > MaxDays)
                throw new InvalidOperationException($"{Section}:Days must be a whole number of days from 1 to {MaxDays}.");
            settings.Days = n;
        }
        return settings;
    }

    private static bool IsTrue(string? value) => bool.TryParse(value, out var on) && on;
}
