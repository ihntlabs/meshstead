using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.Jobs;

/// <summary>
/// Shared job name, instruction, and one-shot clock-reading validation used by both <c>job_manage</c> and HTTP job endpoints.
/// </summary>
public static partial class JobInputValidation
{
    public const int MaxNameChars = 80;
    public const int MaxInstructionChars = 4_000;
    public const int MaxSpaceRun = 20;
    public const int MaxYearsAhead = 10;

    public const string NoName = "A job needs a name.";
    public const string NameTooLong = "A job's name is at most 80 characters.";
    public const string NameHidden = "A job's name can't hold invisible characters or line breaks.";
    public const string NoInstruction = "A job needs an instruction: what the agent does each time it runs.";
    public const string InstructionTooLong = "A job's instruction is at most 4,000 characters.";
    public const string InstructionHidden = "A job's instruction can't hold invisible characters.";
    public const string InstructionPadded = "A job's instruction can't hold more than 20 blank characters in a row or more than two blank lines in a row.";
    public const string OnceUnreadable = "\"once\" must be a date and time on the owner's clock, such as 2026-11-24T07:00.";
    public const string OnceTooFar = "A one-time job can be set at most 10 years ahead.";

    public static (string? Name, string? Refusal) ValidateName(string? raw)
    {
        var name = raw?.Trim() ?? "";
        if (name.Length == 0) return (null, NoName);
        if (name.EnumerateRunes().Count() > MaxNameChars) return (null, NameTooLong);
        if (HasHidden(name, lineBreaks: false)) return (null, NameHidden);
        return (name, null);
    }

    public static (string? Instruction, string? Refusal) ValidateInstruction(string? raw, bool required)
    {
        var instruction = raw?.Trim() ?? "";
        if (instruction.Length == 0) return required ? (null, NoInstruction) : (null, null);
        if (instruction.EnumerateRunes().Count() > MaxInstructionChars) return (null, InstructionTooLong);
        if (HasHidden(instruction, lineBreaks: true)) return (null, InstructionHidden);
        if (HasExcessivePadding(instruction)) return (null, InstructionPadded);
        return (instruction, null);
    }

    public static (JobSchedule? Schedule, string? Refusal) ParseSchedule(
        string? cron,
        string? onceRaw,
        string timeZone,
        DateTimeOffset now)
    {
        DateTimeOffset? once = null;
        if (!string.IsNullOrWhiteSpace(onceRaw))
        {
            if (ClockReading(onceRaw) is not { } reading) return (null, OnceUnreadable);
            if (reading.DateTime > now.UtcDateTime.AddYears(MaxYearsAhead)) return (null, OnceTooFar);
            once = reading;
        }
        return JobTimes.Parse(cron, once, timeZone, now);
    }

    public static bool HasHidden(string text, bool lineBreaks)
    {
        var afterBase = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is 0xFE0E or 0xFE0F)
            {
                if (!afterBase) return true;
                afterBase = false;
                continue;
            }
            if (Ignorable(rune.Value)) return true;
            var category = Rune.GetUnicodeCategory(rune);
            switch (category)
            {
                case UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned:
                    return true;
                case UnicodeCategory.Control when !(lineBreaks && rune.Value is 0x09 or 0x0A or 0x0D):
                    return true;
            }
            afterBase = SelectorBase(rune, category);
        }
        return false;
    }

    public static bool HasExcessivePadding(string text) =>
        SpaceRun().IsMatch(text) || BlankLines().IsMatch(text);

    public static DateTimeOffset? ClockReading(string text)
    {
        if (OncePattern().Match(text.Trim()) is not { Success: true } m) return null;
        int N(int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);
        try
        {
            return new DateTimeOffset(N(1), N(2), N(3), N(4), N(5), 0, TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static bool SelectorBase(Rune rune, UnicodeCategory category) =>
        rune.Value is '#' or '*' or 0x203C or 0x2049
        || (rune.Value != 0x2800 && category is UnicodeCategory.OtherSymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.MathSymbol
            or UnicodeCategory.DecimalDigitNumber);

    private static bool Ignorable(int c) => c is 0x00AD or 0x034F or 0x061C or (>= 0x115F and <= 0x1160) or (>= 0x17B4 and <= 0x17B5)
        or (>= 0x180B and <= 0x180F) or (>= 0x200B and <= 0x200F) or (>= 0x202A and <= 0x202E) or (>= 0x2060 and <= 0x206F) or 0x3164
        or (>= 0xFE00 and <= 0xFE0F) or 0xFEFF or 0xFFA0 or (>= 0x1BCA0 and <= 0x1BCA3) or (>= 0x1D173 and <= 0x1D17A)
        or (>= 0xE0000 and <= 0xE0FFF);

    [GeneratedRegex(@"[\t\p{Zs}\u2800]{21,}")]
    private static partial Regex SpaceRun();

    [GeneratedRegex(@"(?:(?:\r\n|\r(?!\n)|\n)[\t\p{Zs}\u2800]*){4,}")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})(?::[0-5]\d(?:\.\d{1,7})?)?(?:Z|[+-](?:[01]\d|2[0-3])(?::?[0-5]\d)?)?$")]
    private static partial Regex OncePattern();
}
