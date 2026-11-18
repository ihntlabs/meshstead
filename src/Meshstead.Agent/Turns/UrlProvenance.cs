using System.Text.Json;
using Meshstead.Jobs;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Turns;

/// <summary>
/// Which addresses in a call's arguments the turn had seen, rather than composed. An address is seen when it appears,
/// after <see cref="UrlText.Normalize"/> on both sides, in a person's message the prompt held (or a job's trigger acting for the
/// turn's speaker: their instruction, confirmed on the card, or written from the owner's own words in a clean private chat), or in the finished, shown
/// result of a call to a tool whose definition <see cref="ToolDefinition.ProvidesAddresses"/> (exactly the text the model
/// was shown for it). Nothing else is a source: not the agent's own messages, nor another agent's, nor any other job message
/// (outside content: <see cref="JobPosts.IsOutsideFor"/>), nor the thread's
/// summary, nor what a tool that only repeats its arguments returned (<c>terminal</c>, <c>read_file</c>,
/// <c>list_read</c>, <c>artifact_read</c>, a refusal): each of those could turn an address the model wrote into one it
/// "saw". A failed, refused or denied result is never a source either: its words are Meshstead's, not the outside's.
/// <para>
/// One more source is not in the prompt: a gated job's own turn counts the addresses of the job's check, exactly as its trigger carries
/// them (<see cref="CheckAddresses"/>), since its owner approved them on the job's card and the check has just fetched them.
/// </para>
/// </summary>
public static class UrlProvenance
{
    /// <summary>
    /// The candidate addresses in <paramref name="argumentsJson"/> (every string value, at any depth, that normalizes)
    /// that appear in <paramref name="history"/> or <paramref name="steps"/> as the class describes. Normalized, distinct,
    /// in the order they appear in the arguments.
    /// </summary>
    public static List<string> Seen(string argumentsJson, IReadOnlyList<MessageRecord> history, IReadOnlyList<TurnStepRecord> steps,
        IToolCatalog catalog, PersonId speaker) =>
        Seen(argumentsJson, Sources(history, steps, catalog, speaker));

    /// <summary>The candidate addresses in <paramref name="argumentsJson"/> that are in <paramref name="sources"/>.</summary>
    public static List<string> Seen(string argumentsJson, IReadOnlySet<string> sources) =>
        [.. Candidates(argumentsJson).Where(sources.Contains)];

    /// <summary>
    /// Every address the turn has seen: worked out once per step, then asked of each call. With the turn's own
    /// <paramref name="trigger"/> and who set it going (<paramref name="initiatedBy"/>), a gated job's turn adds its check's addresses
    /// (<see cref="CheckAddresses"/>).
    /// </summary>
    public static IReadOnlySet<string> Sources(IReadOnlyList<MessageRecord> history, IReadOnlyList<TurnStepRecord> steps, IToolCatalog catalog,
        PersonId speaker, MessageRecord? trigger = null, IReadOnlyList<Initiator>? initiatedBy = null)
    {
        var providers = catalog.All.Where(t => t.ProvidesAddresses).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (trigger is not null) seen.UnionWith(CheckAddresses(trigger, initiatedBy, speaker));
        foreach (var message in history)
        {
            // A job's trigger acting for the speaker is their instruction, confirmed on the card, or written from the owner's own words in a clean private chat (friction
            // slice 2): its links were seen. Any other job message is outside content.
            if (message.AuthorKind == AuthorKind.Person || JobPosts.IsInstructionFor(message, speaker))
                seen.UnionWith(UrlText.Extract(message.Text));
        }
        foreach (var call in steps.SelectMany(s => s.Calls))
        {
            if (!providers.Contains(call.Tool)) continue;
            // As PromptBuilder shows it: a withheld call's result is never shown, so it is never a source.
            if (StepWithholding.IsWithheld(call)) continue;
            if (call is { State: StepCallState.Done, Outcome: ToolOutcome.Succeeded, Content: { } content })
                seen.UnionWith(UrlText.Extract(content));
        }
        return seen;
    }

    /// <summary>
    /// The addresses a gated job's own turn may fetch as confirmed: exactly those its <paramref name="trigger"/> carries from the job's
    /// check (<see cref="JobPost.Fetch"/>, as approved on the job's card when the trigger was posted), each normalized as a call's address
    /// is. Only when that trigger is the turn's own, gated, written by the very job that set the turn going (<see cref="Initiators.JobOf"/>),
    /// and acting for <paramref name="speaker"/>. Nothing for any other turn: a person's turn, another job's, or the same job's turn in
    /// another run reading an older trigger in its history. Not the host, not a prefix, and never an address found in what was fetched.
    /// </summary>
    public static IEnumerable<string> CheckAddresses(MessageRecord trigger, IReadOnlyList<Initiator>? initiatedBy, PersonId speaker) =>
        Initiators.JobOf(initiatedBy) is { } job && JobTools.IsGated(trigger, initiatedBy ?? []) && JobPosts.IsInstructionFor(trigger, speaker)
        && Guid.TryParse(trigger.AuthorId, out var author) && author == job && trigger.Job!.Fetch is { } fetch
            ? fetch.Select(UrlText.Normalize).OfType<string>()
            : [];

    /// <summary>Every string value in the arguments, at any depth, that normalizes. None when they are not JSON.</summary>
    private static List<string> Candidates(string argumentsJson)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(argumentsJson)) return found;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            Walk(doc.RootElement, found);
        }
        catch (JsonException)
        {
            // Arguments that aren't JSON are refused before any tool sees them; nothing in them was seen.
        }
        return found;
    }

    private static void Walk(JsonElement element, List<string> found)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                if (UrlText.Normalize(element.GetString()) is { } url && !found.Contains(url, StringComparer.Ordinal)) found.Add(url);
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject()) Walk(property.Value, found);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Walk(item, found);
                break;
        }
    }
}
