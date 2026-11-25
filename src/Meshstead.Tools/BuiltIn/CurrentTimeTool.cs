using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Meshstead.Tools;

/// <summary>
/// <c>current_time</c>: the date, time and day of the week now, in a time zone the model names (an IANA name such as
/// <c>America/New_York</c>; UTC when it names none). An unknown zone is a failed result.
/// </summary>
public sealed partial class CurrentTimeTool(TimeProvider clock) : ITool
{
    public const string Name = "current_time";

    public ToolDefinition Definition { get; } = new(
        Name,
        "The current date, time and day of the week. Pass time_zone, an IANA time zone name such as America/New_York, " +
        "to get it in that zone; the \"This turn\" note says each person's zone. Without one it is UTC.",
        """{"type":"object","properties":{"time_zone":{"type":"string","description":"An IANA time zone name, such as America/New_York. UTC if left out."}}}""",
        ToolEffect.Read,
        TimeSpan.FromSeconds(5), Group: ToolGroups.Basics);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var room = Visibility.Of(Scope.Room(ctx.Room));
        string id;
        try
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            id = args.RootElement.ValueKind == JsonValueKind.Object && args.RootElement.TryGetProperty("time_zone", out var z)
                && z.ValueKind != JsonValueKind.Null
                ? (z.ValueKind == JsonValueKind.String ? z.GetString() ?? "" : z.GetRawText())
                : "UTC";
        }
        catch (JsonException)
        {
            return Task.FromResult(ToolResult.Fail("current_time's arguments were not valid JSON.", room));
        }

        if (!TryFind(id, out var zone))
            return Task.FromResult(ToolResult.Fail(
                $"'{(id.Length > 64 ? id[..64] + "…" : id)}' isn't a time zone current_time knows. Use an IANA name such as America/New_York, or leave it out for UTC.", room));

        var now = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone);
        var text = $"{now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} ({now.DayOfWeek}), {zone.Id}";
        return Task.FromResult(ToolResult.Ok(text, room));
    }

    private static bool TryFind(string id, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Utc;
        // On Linux a zone name is a path under the zoneinfo folder: only a name shaped like one is looked up.
        if (!ZoneName().IsMatch(id)) return false;
        return TimeZoneInfo.TryFindSystemTimeZoneById(id, out zone!);
    }

    // "UTC", "America/New_York", "America/Argentina/Buenos_Aires", "Etc/GMT+5". No dots, so no "..".
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_+\-]*(/[A-Za-z0-9_+\-]+){0,3}\z")]
    private static partial Regex ZoneName();
}
