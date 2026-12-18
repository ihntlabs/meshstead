using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Skills;

/// <summary>A strictly harness-authored structural friction tag anchored to a turn/step version.</summary>
public sealed record SkillReviewFrictionNote(long Version, Guid TurnId, string Tag);

/// <summary>Structural friction notes and per-skill usage deltas extracted without ever reading raw tool outputs.</summary>
public sealed record SkillReviewFrictionReport(
    IReadOnlyList<SkillReviewFrictionNote> Notes,
    IReadOnlyDictionary<string, SkillUsageDelta> SkillUsage,
    bool HasNewFriction);

/// <summary>
/// Extracts prompt-injection-safe structural friction markers (doom loops, verifier nudges, user retries, failed turns,
/// mid-turn steering, compactions) and skill usage counts from persisted <see cref="TurnRecord"/> and
/// <see cref="TurnStepRecord"/> history. Never reads tool stdout/stderr or raw user steering text.
/// </summary>
public static class SkillReviewFriction
{
    public static SkillReviewFrictionReport Extract(
        IReadOnlyList<TurnRecord> turns,
        IReadOnlyList<MessageRecord> messages,
        IReadOnlyList<TurnStepRecord> steps,
        string agent,
        IReadOnlySet<string> knownTools,
        long reviewedTo,
        DateTimeOffset? offRecordFrom = null)
    {
        if (turns.Count == 0)
            return new SkillReviewFrictionReport([], new Dictionary<string, SkillUsageDelta>(StringComparer.Ordinal), false);

        var offRecordTurns = messages
            .Where(m => m is { AuthorKind: AuthorKind.Agent, TurnId: not null, OffRecord: true })
            .Select(m => m.TurnId!.Value)
            .ToHashSet();

        var messagesById = messages.ToDictionary(m => m.Id);
        var repliesByTurn = messages
            .Where(m => m is { AuthorKind: AuthorKind.Agent, TurnId: not null, OffRecord: false })
            .GroupBy(m => m.TurnId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(m => m.Version).Last());

        var stepsByTurn = steps
            .Where(s => s.Agent == agent)
            .GroupBy(s => s.TurnId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<TurnStepRecord>)[.. g.OrderBy(s => s.Step)]);

        var onRecordTurns = turns
            .Where(t => t.Agent == agent && !Initiators.ByJob(t.InitiatedBy) && !offRecordTurns.Contains(t.Id))
            .Where(t =>
            {
                if (offRecordFrom is null) return true;
                if (repliesByTurn.TryGetValue(t.Id, out var reply)) return reply.At < offRecordFrom.Value;
                if (t.StartedAt is { } started) return started < offRecordFrom.Value;
                if (messagesById.TryGetValue(t.TriggerMessageId, out var trigger)) return trigger.At < offRecordFrom.Value;
                return false;
            })
            .ToList();

        // Any on-record turn sharing a TriggerMessageId with a later turn was retried by a person.
        var retriedTurns = new HashSet<Guid>();
        foreach (var group in onRecordTurns.Where(t => t.TriggerMessageId != Guid.Empty).GroupBy(t => t.TriggerMessageId))
        {
            var ordered = group.OrderBy(t => t.StartedAt ?? DateTimeOffset.MinValue).ThenBy(t => t.Id).ToList();
            for (var i = 0; i < ordered.Count - 1; i++)
                retriedTurns.Add(ordered[i].Id);
        }

        var notes = new List<SkillReviewFrictionNote>();
        var usage = new Dictionary<string, SkillUsageDelta>(StringComparer.Ordinal);
        var hasNewFriction = false;

        foreach (var turn in onRecordTurns.OrderBy(t => t.StartedAt ?? DateTimeOffset.MinValue).ThenBy(t => t.Id))
        {
            stepsByTurn.TryGetValue(turn.Id, out var turnSteps);
            turnSteps ??= [];
            repliesByTurn.TryGetValue(turn.Id, out var reply);
            messagesById.TryGetValue(turn.TriggerMessageId, out var trigger);

            var version = turnSteps.Count > 0
                ? turnSteps.Max(s => s.Version)
                : reply?.Version ?? trigger?.Version ?? 0;
            if (version <= 0) continue;

            var turnTags = new List<string>();
            var hasDoomLoop = false;

            var doom = DoomLoopDetector.Detect(turnSteps);
            if (doom.Action != DoomLoopAction.None)
            {
                hasDoomLoop = true;
                var action = doom.Action == DoomLoopAction.CircuitBreak ? "circuit-break" : "nudge";
                var kind = doom.Kind switch
                {
                    DoomLoopKind.IdenticalCalls => "identical calls",
                    DoomLoopKind.AlternatingCalls => "alternating calls",
                    DoomLoopKind.RepeatedFailures => "repeated failures",
                    _ => "loop",
                };
                var safeTool = knownTools.Contains(doom.ToolName) ? doom.ToolName : "unknown tool";
                turnTags.Add($"doom-loop {action} ({kind} on {safeTool})");
            }

            if (turn.VerificationNudged)
                turnTags.Add("pre-completion verifier nudged for unverified workspace edits");

            var retried = retriedTurns.Contains(turn.Id);
            if (retried)
                turnTags.Add("person retried this turn");

            var failed = turn.Status == TurnStatus.Failed;
            if (failed)
                turnTags.Add("turn failed");

            if (turn.SteeringNotes.Count > 0)
                turnTags.Add("person steered mid-turn");

            if (turn.Compactions > 0)
                turnTags.Add("thread compacted during turn");

            var escalatedReason = turn.LatestSwitchReason is { } latestSwitch && latestSwitch.IsFrictionEscalation()
                ? latestSwitch
                : turn.SwitchReason is { } firstSwitch && firstSwitch.IsFrictionEscalation()
                    ? firstSwitch
                    : (FallbackReason?)null;
            if (escalatedReason is { } esc)
            {
                var escLabel = esc switch
                {
                    FallbackReason.DoomLoop => "doom-loop",
                    FallbackReason.VerificationFailed => "verification failed",
                    FallbackReason.ContextOverflow => "context overflow",
                    _ => "escalated",
                };
                turnTags.Add($"model escalated to backup ({escLabel})");
            }

            foreach (var tag in turnTags)
                notes.Add(new SkillReviewFrictionNote(version, turn.Id, tag));

            if (turnTags.Count > 0 && version > reviewedTo)
                hasNewFriction = true;

            if (version <= reviewedTo) continue;

            var hasTurnFriction = hasDoomLoop || turn.VerificationNudged || retried || failed || escalatedReason is not null;
            var usedSkills = ExtractLoadedSkills(turnSteps, trigger);
            if (usedSkills.Count == 0) continue;

            var turnAt = turn.LastActivityAt ?? turn.StartedAt ?? trigger?.At ?? DateTimeOffset.UtcNow;
            foreach (var skillName in usedSkills)
            {
                if (usage.TryGetValue(skillName, out var prev))
                {
                    usage[skillName] = new SkillUsageDelta(
                        prev.Uses + 1,
                        prev.FrictionUses + (hasTurnFriction ? 1 : 0),
                        prev.LastUsedAt > turnAt ? prev.LastUsedAt : turnAt);
                }
                else
                {
                    usage[skillName] = new SkillUsageDelta(1, hasTurnFriction ? 1 : 0, turnAt);
                }
            }
        }

        return new SkillReviewFrictionReport(notes, usage, hasNewFriction);
    }

    private static HashSet<string> ExtractLoadedSkills(IReadOnlyList<TurnStepRecord> turnSteps, MessageRecord? trigger)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in turnSteps)
        {
            foreach (var call in step.Calls)
            {
                if (call is not { State: StepCallState.Done, Outcome: ToolOutcome.Succeeded } || StepWithholding.IsWithheld(call))
                    continue;
                if (string.Equals(call.Tool, SkillTools.View, StringComparison.Ordinal))
                {
                    if (ReadStringProperty(call.ArgumentsJson, "name") is { Length: > 0 } viewed)
                        names.Add(viewed);
                }
                else if (string.Equals(call.Tool, SkillTools.RunScript, StringComparison.Ordinal))
                {
                    if (ReadStringProperty(call.ArgumentsJson, "skill") is { Length: > 0 } ranSkill)
                        names.Add(ranSkill);
                }
            }
        }

        if (trigger is { OffRecord: false })
        {
            var parsed = SkillSlashCommand.Parse(trigger.Text);
            if (parsed.Kind is SkillSlashKind.ExplicitSkill or SkillSlashKind.Shorthand
                && !string.IsNullOrWhiteSpace(parsed.SkillName))
            {
                names.Add(parsed.SkillName.Trim());
            }
        }

        return names;
    }

    private static string? ReadStringProperty(string argumentsJson, string property)
    {
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.TryGetProperty(property, out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString()?.Trim()
                : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
