namespace Meshstead.Web;

/// <summary>
/// How long backups keep what was deleted (<c>Meshstead:Backup</c>): the delete dialogs say it, and Wolverine's dead letters,
/// which may hold a tool result, expire after the same number of days so the sentence stays true.
/// </summary>
public sealed class BackupSettings
{
    public const string Section = "Meshstead:Backup";

    /// <summary>Days the nightly dumps are kept (<c>MESHSTEAD_BACKUP_DAYS</c>).</summary>
    public int Days { get; set; } = 14;

    /// <summary>An off-box copy of the backups is configured: the dialogs add that those copies are the person's to remove.</summary>
    public bool OffBox { get; set; }

    /// <summary>
    /// Reads the section. <c>OffBox</c> is true only for a value that parses as true: compose passes an empty string when there
    /// is no off-box copy. <c>Days</c> left out or empty is 14; anything else that is not a whole number of days from 1 stops
    /// startup, since the dialog would otherwise state a number the backups do not keep.
    /// </summary>
    public static BackupSettings Read(IConfiguration config)
    {
        var section = config.GetSection(Section);
        var settings = new BackupSettings { OffBox = bool.TryParse(section["OffBox"], out var offBox) && offBox };
        if (section["Days"] is { Length: > 0 } days)
        {
            if (!int.TryParse(days, out var n) || n < 1)
                throw new InvalidOperationException($"{Section}:Days must be a whole number of days, at least 1.");
            settings.Days = n;
        }
        return settings;
    }
}
