using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

/// <summary>
/// One part as the chat draws it: what <see cref="TurnPartAdded"/> carries, with its data as JSON (versioned by
/// <see cref="Kind"/> and <see cref="KindVersion"/>) rather than as the string it is stored in. <see cref="Summary"/> is what a
/// reader that does not know the kind draws.
/// <para>Two values are equal when they say the same thing: <see cref="Data"/> is compared by its JSON text, since a
/// <see cref="JsonElement"/> is equal only to itself.</para>
/// </summary>
public sealed record PartView(string PartId, string Kind, int KindVersion, string? CallId, string Summary, JsonElement Data)
{
    public bool Equals(PartView? other) =>
        other is not null
        && PartId == other.PartId && Kind == other.Kind && KindVersion == other.KindVersion && CallId == other.CallId
        && Summary == other.Summary && Data.GetRawText() == other.Data.GetRawText();

    public override int GetHashCode() => HashCode.Combine(PartId, Kind, KindVersion, CallId, Summary, Data.GetRawText());

    internal static JsonElement DataOf(string? dataJson)
    {
        // Data that is missing or not JSON is drawn as null: the part still says what it is by its summary, and this never throws.
        if (string.IsNullOrWhiteSpace(dataJson)) return JsonSerializer.SerializeToElement<object?>(null);
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return JsonSerializer.SerializeToElement<object?>(null); }
    }
}

/// <summary>
/// A part and where it belongs: the <c>turnPart</c> the hub sends live, and, from <see cref="From(ChatArtifact)"/>, the same
/// part read back from its projected document (Task 9's list), so what a client draws from either is identical.
/// <see cref="Seq"/> is the position in the thread's stream of the event that added the part: the chat's order.
/// </summary>
public sealed record TurnPartView(Guid ThreadId, Guid TurnId, long Seq, DateTimeOffset At, PartView Part)
{
    public static TurnPartView From(Guid threadId, TurnPartAdded e, long seq) =>
        new(threadId, e.TurnId, seq, e.At, new PartView(e.PartId, e.Kind, e.KindVersion, e.CallId, e.Summary, PartView.DataOf(e.DataJson)));

    /// <summary>A projected file part: <see cref="ChatArtifact"/> is only ever one of kind <see cref="TurnPartKinds.File"/>, version 1.</summary>
    public static TurnPartView From(ChatArtifact a) =>
        new(a.ThreadId, a.TurnId, a.Seq, a.At,
            new PartView(a.Id, TurnPartKinds.File, TurnPartKinds.FileVersion, a.CallId, a.Summary, PartView.DataOf(a.DataJson)));
}
