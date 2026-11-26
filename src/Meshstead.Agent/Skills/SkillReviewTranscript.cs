using System.Text;
using System.Text.Json;
using Meshstead.Jobs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Skills;

/// <summary>
/// A conversation as a review is shown it: numbered messages marked with who wrote them, and the agent's own calls by name, arguments and
/// outcome. Never what a tool returned, never a call kept from this audience. Pure.
/// </summary>
/// <param name="Text">The transcript.</param>
/// <param name="Citable">The numbered messages a change may cite: those of people in the room now.</param>
/// <param name="UpToVersion">The highest stream version shown, or the one it was given when nothing newer is.</param>
public sealed record SkillReviewTranscript(string Text, IReadOnlyDictionary<int, MessageRecord> Citable, long UpToVersion)
{
    public const string ReviewedLine = "--- already reviewed above this line ---";
    public const int MaxArgumentChars = 500;
    public const int MaxMessageChars = 20_000;
    private const int NumberChars = 8;

    /// <param name="outsideFrom">
    /// From when agents' messages and calls are left out (a shared room whose chat has read outside content: the agent's own words can repeat
    /// what it read); null when they all stay.
    /// </param>
    /// <param name="held">The secrets to take out before anything is cut: half a key is still most of one.</param>
    public static SkillReviewTranscript Build(IReadOnlyList<MessageRecord> messages, IReadOnlyList<TurnStepRecord> steps, string agent,
        IReadOnlySet<Guid> people, Func<MessageRecord, string> author, IReadOnlySet<string> knownTools, IReadOnlyList<string> held,
        DateTimeOffset? outsideFrom, long reviewedTo, int maxChars, DateTimeOffset? offRecordFrom = null)
    {
        var cut = Earlier(outsideFrom, offRecordFrom);
        bool IsCut(DateTimeOffset at) => cut is { } from && at >= from;
        var shown = messages.Where(m => !m.OffRecord && (m.AuthorKind == AuthorKind.Person || !IsCut(m.At))).ToList();
        var calls = Calls(messages, steps, agent, cut)
            .SelectMany(s => s.Calls.Select(c => (s.Step.Version, Line: CallLine(c, knownTools, held))));

        var entries = shown.Select(m => (m.Version, Message: (MessageRecord?)m, Text: $"[{Name(author(m))}] ({Mark(m, people)}) {Indented(Cut(SecretForms.ScrubText(m.Text, held), Math.Min(MaxMessageChars, maxChars / 4)))}\n"))
            .Concat(calls.Select(c => (c.Version, Message: (MessageRecord?)null, Text: c.Line + "\n")))
            .OrderBy(e => e.Version)
            .ToList();

        // Cut from the front to the newest that fit, as they are shown; the numbers are those of what is kept.
        var first = entries.Count;
        for (var size = 0; first > 0; first--)
        {
            size += entries[first - 1].Text.Length + NumberChars;
            if (size > maxChars) break;
        }

        var text = new StringBuilder();
        var citable = new Dictionary<int, MessageRecord>();
        var number = 0;
        var line = false;
        var upTo = reviewedTo;
        foreach (var (version, message, shownAs) in entries.Skip(first))
        {
            if (version > reviewedTo && !line && text.Length > 0) text.Append(ReviewedLine).Append('\n');
            line |= version > reviewedTo;
            upTo = Math.Max(upTo, version);
            if (message is not null)
            {
                number++;
                if (Mark(message, people) == "person") citable[number] = message;
                text.Append('#').Append(number).Append(' ');
            }
            text.Append(shownAs);
        }
        return new SkillReviewTranscript(text.ToString(), citable, upTo);
    }

    /// <summary>The agent's calls a review is shown, by step: finished, not kept from this audience, and not from after the outside read.</summary>
    public static IEnumerable<(TurnStepRecord Step, IReadOnlyList<StepCall> Calls)> Calls(IReadOnlyList<MessageRecord> messages,
        IReadOnlyList<TurnStepRecord> steps, string agent, DateTimeOffset? outsideFrom)
    {
        // A turn's calls stay only when its reply is there, was not flagged off-record, and came before any outside/off-record cutoff.
        var offRecordTurns = messages
            .Where(m => m is { AuthorKind: AuthorKind.Agent, TurnId: not null, OffRecord: true })
            .Select(m => m.TurnId!.Value)
            .ToHashSet();
        var before = messages
            .Where(m => m is { AuthorKind: AuthorKind.Agent, TurnId: not null, OffRecord: false } && (outsideFrom is null || m.At < outsideFrom))
            .Select(m => m.TurnId!.Value)
            .ToHashSet();
        return steps
            .Where(s => s.Agent == agent && !offRecordTurns.Contains(s.TurnId) && (outsideFrom is null || before.Contains(s.TurnId)))
            .Select(s => (s, (IReadOnlyList<StepCall>)[.. s.Calls.Where(c => c is { State: StepCallState.Done, Outcome: not null } && !StepWithholding.IsWithheld(c))]))
            .Where(s => s.Item2.Count > 0);
    }

    private static string Mark(MessageRecord m, IReadOnlySet<Guid> people) => m.AuthorKind switch
    {
        AuthorKind.Person => Guid.TryParse(m.AuthorId, out var id) && people.Contains(id) ? "person" : "left",
        AuthorKind.Agent => "agent",
        _ => "scheduled",
    };

    private static string CallLine(StepCall call, IReadOnlySet<string> knownTools, IReadOnlyList<string> held)
    {
        var arguments = Compact(SecretForms.Scrub(call.ArgumentsJson, held));
        arguments = Cut(arguments, MaxArgumentChars);
        var outcome = call.Outcome switch
        {
            ToolOutcome.Succeeded => "ok",
            ToolOutcome.Failed => "failed",
            ToolOutcome.Refused => "refused",
            _ => "denied",
        };
        // A name that is no tool's is the model's own text.
        return $"→ {(knownTools.Contains(call.Tool) ? call.Tool : "unknown tool")} {Indented(arguments)}: {outcome}";
    }

    /// <summary>The earlier of two cutoffs, or whichever is set.</summary>
    internal static DateTimeOffset? Earlier(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a < b ? a : b;

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    // Stored arguments are indented JSON; a review is shown them on as few lines as they allow.
    private static string Compact(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(doc.RootElement);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    // One line, and nothing that could close the name's own brackets or imitate a mark.
    private static string Name(string name) =>
        new([.. PromptBuilder.OneLine(name).Where(c => c is not ('[' or ']' or '(' or ')'))]);

    // What ends a line: the line feed itself, and a carriage return, next line, line and paragraph separator, and vertical and form feed.
    private static readonly char[] LineEnds = ['\r', (char)0x85, (char)0x2028, (char)0x2029, (char)0x0B, (char)0x0C];

    // Every line after the first is indented, so no text starts a line that reads as another message, a call or the reviewed line.
    private static string Indented(string text)
    {
        var one = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (var end in LineEnds) one = one.Replace(end, '\n');
        return one.Replace("\n", "\n    ", StringComparison.Ordinal);
    }
}
