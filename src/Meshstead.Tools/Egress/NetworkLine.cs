using System.Globalization;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>
/// A command's Network line: what its window recorded, in one line the model reads right after the command's exit line, before the
/// undo note and anything the command printed (<c>CommandRun.Describe</c>). It is the core's own, built from the core's record after the
/// sandbox answered.
/// <list type="bullet">
/// <item>No connection at all: <c>Network: no connections.</c></item>
/// <item>Otherwise one entry per row of the record, in its order, joined by <c> · </c>: an allowed host and port with the bytes down and
/// up (<c>pypi.org:443 ↓ 3.1 MB ↑ 9 KB</c>), a refused one with the refusal's sentence (<c>192.168.1.20:443 refused: …</c>); then the
/// count when there was more than one (<c>(4 connections)</c>), and the note of a cut (<see cref="EgressEnds.Note"/>).</item>
/// <item>The rows the record left out are counted at the end (<c>· 3 more</c>).</item>
/// </list>
/// A row whose verdict is <see cref="EgressRefusal.CarriesKey"/> is written as <c>(a name carrying a key)</c>, whatever its host says:
/// the rule is the verdict's, so a row built with its host kept still never writes it.
/// </summary>
public static class NetworkLine
{
    public const string None = "Network: no connections.";

    /// <summary>What stands for a host that carries something shaped like a key.</summary>
    public const string HiddenHost = "(a name carrying a key)";

    public static string Of(EgressRecord record)
    {
        if (record.Rows.Count == 0 && record.More == 0) return None;
        var entries = record.Rows.Select(Entry).ToList();
        if (record.More > 0) entries.Add($"{record.More.ToString(CultureInfo.InvariantCulture)} more");
        return "Network: " + string.Join(" · ", entries);
    }

    private static string Entry(EgressRow row)
    {
        var hidden = row.Verdict.Refused == EgressRefusal.CarriesKey || row.Host is null;
        var target = hidden ? HiddenHost : $"{row.Host}:{row.Port.ToString(CultureInfo.InvariantCulture)}";
        var what = row.Verdict.Refused is { } refused
            ? $"{target} refused: {EgressWire.Says(refused, row.Verdict.Figure)}"
            : $"{target} ↓ {Size(row.Down)} ↑ {Size(row.Up)}";
        if (row.Count > 1) what += $" ({row.Count.ToString(CultureInfo.InvariantCulture)} connections)";
        if (row.Cut?.Note() is { } note) what += ", " + note;
        return what;
    }

    private static readonly string[] Units = ["KB", "MB", "GB", "TB"];

    /// <summary>
    /// A byte count in decimal units: whole bytes under 1,000 (<c>512 B</c>), then KB, MB, GB and TB, with one decimal below 10
    /// (<c>3.1 MB</c>, <c>9 KB</c>) and none from 10 (<c>42 MB</c>). A count that rounds to 1,000 of a unit is written in the next.
    /// </summary>
    public static string Size(long bytes)
    {
        if (bytes < 1000) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        double value = bytes;
        foreach (var unit in Units)
        {
            value /= 1000;
            var rounded = Math.Round(value, value < 10 ? 1 : 0, MidpointRounding.AwayFromZero);
            if (rounded < 1000 || unit == Units[^1])
                return rounded.ToString(rounded < 10 ? "0.#" : "0", CultureInfo.InvariantCulture) + " " + unit;
        }
        throw new InvalidOperationException("unreachable");
    }
}
