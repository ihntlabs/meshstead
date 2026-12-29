namespace Meshstead.Rooms;

/// <summary>
/// What of a step an audience is shown besides its calls' results. What the agent said beside its calls and what it asked
/// them to do can carry what it had read, so a step's text and every call's arguments are withheld when a call in that
/// step is withheld, when an earlier step of the same turn had one, or when the caller says the step itself may not be
/// shown. The calls stay, with no arguments, so each still pairs with its result.
/// </summary>
public static class StepWithholding
{
    /// <summary>A withheld call's arguments: an empty object, which every provider accepts.</summary>
    public const string NoArguments = "{}";

    /// <summary>Marked withheld, or finished with nothing to show: either way, nothing of the call is shown.</summary>
    public static bool IsWithheld(StepCall call) => call.Withheld || call is { State: StepCallState.Done, Content: null };

    /// <summary>Whether anything the step itself said or asked is shown: a silenced step carries none of what its prompt held.</summary>
    public static bool Speaks(TurnStepRecord step) => !string.IsNullOrEmpty(step.Text) || step.Calls.Any(c => c.ArgumentsJson != NoArguments);

    /// <summary>
    /// <paramref name="steps"/> in the same order, each withheld one (see the class) replaced by a copy with no text and
    /// no arguments. A step <paramref name="exempt"/> says is the turn being decided is not withheld for its calls (it
    /// wrote them from what this audience may see), only by <paramref name="alsoWithheld"/>. The records given are never changed.
    /// </summary>
    public static List<TurnStepRecord> Apply(IReadOnlyList<TurnStepRecord> steps, Func<TurnStepRecord, bool>? alsoWithheld = null,
        Func<TurnStepRecord, bool>? exempt = null)
    {
        // Per turn, the first step that is withheld itself: it and every later step of that turn lose what they said.
        var from = steps
            .Where(s => (exempt?.Invoke(s) != true && s.Calls.Any(IsWithheld)) || alsoWithheld?.Invoke(s) == true)
            .GroupBy(s => s.TurnId)
            .ToDictionary(g => g.Key, g => g.Min(s => s.Step));
        return [.. steps.Select(s => from.TryGetValue(s.TurnId, out var first) && s.Step >= first ? Silenced(s) : s)];
    }

    private static TurnStepRecord Silenced(TurnStepRecord step) => new()
    {
        Id = step.Id,
        ThreadId = step.ThreadId,
        TurnId = step.TurnId,
        Step = step.Step,
        Agent = step.Agent,
        InReplyTo = step.InReplyTo,
        Text = null,
        Provider = step.Provider,
        Version = step.Version,
        Calls = [.. step.Calls.Select(c =>
        {
            var callWithheld = IsWithheld(c);
            return new StepCall
            {
                CallId = c.CallId,
                Tool = c.Tool,
                ArgumentsJson = NoArguments,
                State = c.State,
                Outcome = c.Outcome,
                Content = callWithheld ? null : c.Content,
                Scope = c.Scope,
                Truncated = c.Truncated,
                Withheld = c.Withheld,
                ApprovedBy = c.ApprovedBy,
                ApprovedMode = c.ApprovedMode,
                Images = !callWithheld && c.Images is { Count: > 0 } ? [.. c.Images] : null,
                ContentId = callWithheld ? null : c.ContentId,
                ContentLength = callWithheld ? null : c.ContentLength,
                CutAtChars = callWithheld ? null : c.CutAtChars,
            };
        })],
    };
}
