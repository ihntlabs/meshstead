using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>artifact_read</c>: reads a page of an artifact, such as a tool result that was too long to show whole. A page is up
/// to <see cref="PageChars"/> characters from <c>offset</c>, followed by <c>[characters a–b of n]</c>; the next page
/// starts at b. The result is the artifact's own visibility. An artifact the turn may not read, one from another org
/// and one that does not exist all answer <see cref="NotHere"/>.
/// </summary>
public sealed class ArtifactReadTool : ITool
{
    public const string Name = "artifact_read";
    /// <summary>
    /// The most a page holds: just under <see cref="ToolSettings.MaxResultChars"/>, so a page and its footer are never themselves cut.
    /// Under a smaller cap (a small window) a page is smaller (<see cref="PageFor"/>).
    /// </summary>
    public const int PageChars = 60_000;

    /// <summary>Room kept for the footer <c>[characters a–b of n]</c> inside a result cap.</summary>
    private const int FooterRoom = 100;

    /// <summary>The least a page is cut to, whatever the cap says.</summary>
    private const int MinPageChars = 1_000;

    /// <summary>A page for a call whose result may be <paramref name="resultCap"/> characters (0: not known): <see cref="PageChars"/> or what fits.</summary>
    internal static int PageFor(int resultCap) =>
        resultCap <= 0 ? PageChars : Math.Min(PageChars, Math.Max(MinPageChars, resultCap - FooterRoom));
    public const string NotHere = "There is no artifact with that id here.";

    private const string Schema =
        """{"type":"object","properties":{"id":{"type":"string","description":"The artifact's id, as a cut result names it."},"offset":{"type":"integer","minimum":0,"description":"Where to start, in characters. Leave it out to start at the beginning."}},"required":["id"]}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Reads part of an artifact, such as a tool result that was too long to show whole. Give the id the cut result names. "
        + $"Each read returns up to {PageChars.ToString("N0", CultureInfo.InvariantCulture)} characters, then [characters a–b of n]: "
        + "to read on, call again with offset b.",
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(10), Group: ToolGroups.Basics);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        // Every answer that shows no artifact is the room's, so a refusal looks the same whatever the reason.
        var room = Visibility.Of(Scope.Room(ctx.Room));
        if (!TryRead(call.ArgumentsJson, out var id, out var offset, out var error))
            return ToolResult.Fail(error, room);

        var artifact = await services.GetRequiredService<ArtifactStore>().ReadForAsync(id, ctx, ct);
        if (artifact is null || ArtifactStore.VisibilityOf(artifact) is not { } visibility)
            return ToolResult.Fail(NotHere, room);

        var text = artifact.Text;
        // Neither edge of a page falls inside a character: an offset between its halves starts at the whole character.
        var start = TextCuts.End(text, (int)Math.Min(offset, text.Length));
        var page = PageFor(services.GetRequiredService<ToolCallScope>().MaxResultChars);
        var end = TextCuts.End(text, Math.Min(start + page, text.Length));
        var footer = string.Create(CultureInfo.InvariantCulture, $"[characters {start}–{end} of {text.Length}]");
        return ToolResult.Ok(start == end ? footer : text[start..end] + "\n" + footer, visibility);
    }

    /// <summary>Reads <c>id</c> (required, not blank) and <c>offset</c> (a whole number, 0 or more; 0 when left out).</summary>
    private static bool TryRead(string json, out string id, out long offset, out string error)
    {
        id = "";
        offset = 0;
        error = "";
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "The arguments were not valid JSON.";
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "The arguments were not a JSON object.";
            return false;
        }

        if (!root.TryGetProperty("id", out var i) || i.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(i.GetString()))
        {
            error = "Say which artifact: \"id\" is required.";
            return false;
        }
        id = i.GetString()!.Trim();

        if (root.TryGetProperty("offset", out var o) && o.ValueKind != JsonValueKind.Null)
        {
            if (o.ValueKind != JsonValueKind.Number || !o.TryGetInt64(out offset) || offset < 0)
            {
                error = "\"offset\" must be a whole number, 0 or more.";
                return false;
            }
        }
        return true;
    }
}
