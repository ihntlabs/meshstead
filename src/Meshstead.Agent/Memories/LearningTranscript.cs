using System.Globalization;
using System.Text;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Turns;

namespace Meshstead.Memories;

/// <summary>
/// Numbered transcript of plain person messages eligible for memory learning, plus the stream version reached.
/// </summary>
public sealed record LearningTranscript(string Text, IReadOnlyDictionary<int, MessageRecord> Numbered, long UpToVersion)
{
    public const int MaxChars = 40_000;
    public const int MaxMessageChars = 4_000;

    /// <summary>
    /// Builds a transcript from <paramref name="messages"/> (oldest first). Only plain room-scoped person messages
    /// that are not off the record, carry no tags, have no targeted shares, precede <paramref name="outsideFrom"/>,
    /// and pass held-secret and key-shape scrubbing are shown. <see cref="UpToVersion"/> advances past every message
    /// examined before hitting <see cref="MaxChars"/> (including dropped ones) so skipped batches still move forward.
    /// </summary>
    public static LearningTranscript Build(IReadOnlyList<MessageRecord> messages, Func<MessageRecord, string> author,
        IReadOnlyList<string> held, DateTimeOffset? outsideFrom, Guid roomId, int maxChars = MaxChars)
    {
        var limit = Math.Max(1, maxChars);
        var prepared = HeldSecrets.Of(held);
        var roomScope = Scope.Room(new RoomId(roomId));
        var sb = new StringBuilder();
        var numbered = new Dictionary<int, MessageRecord>();
        long upTo = 0;
        var index = 0;

        foreach (var m in messages)
        {
            if (IsEligible(m, outsideFrom, roomScope))
            {
                var cleaned = AnswerText.Clean(m.Text, prepared, out var removed, out var masked);
                if (removed == 0 && masked == 0
                    && !cleaned.Contains(SecretForms.Removed, StringComparison.Ordinal)
                    && !cleaned.Contains(SecretForms.Unchecked, StringComparison.Ordinal))
                {
                    var body = PromptBuilder.OneLine(cleaned);
                    if (body.Length > MaxMessageChars) body = body[..MaxMessageChars];
                    if (body.Length > 0)
                    {
                        var nextIndex = index + 1;
                        var stamp = m.At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var line = $"[{nextIndex}] {PromptBuilder.OneLine(author(m))} ({stamp}): {body}";
                        var needed = (sb.Length > 0 ? 1 : 0) + line.Length;
                        if (sb.Length + needed > limit)
                        {
                            // Wait to include further messages in the next batch unless nothing was shown yet.
                            if (numbered.Count > 0) break;
                            var avail = Math.Max(0, limit - (line.Length - body.Length));
                            line = $"[{nextIndex}] {PromptBuilder.OneLine(author(m))} ({stamp}): {body[..Math.Min(body.Length, avail)]}";
                        }
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(line);
                        index = nextIndex;
                        numbered[index] = m;
                    }
                }
            }

            if (m.Version > upTo) upTo = m.Version;
        }

        return new LearningTranscript(sb.ToString(), numbered, upTo);
    }

    private static bool IsEligible(MessageRecord m, DateTimeOffset? outsideFrom, Scope roomScope) =>
        m.AuthorKind == AuthorKind.Person
        && !m.OffRecord
        && m.Tags.Count == 0
        && m.SharedWith.Count == 0
        && Scope.TryParse(m.Scope, out var scope) && scope == roomScope
        && (outsideFrom is null || m.At < outsideFrom.Value);
}
