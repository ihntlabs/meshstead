using Meshstead.Memories;
using Meshstead.Skills;
using Meshstead.Tools;

namespace Meshstead.Jobs;

/// <summary>
/// The names a job's tools and its turn's reply rule go by, and what a job's turn is offered (scheduling design §3, §4 step 3).
/// </summary>
public static class JobTools
{
    /// <summary>Creates, changes, pauses, resumes or deletes a job (S1, Task 5). Never offered to a job's own turn.</summary>
    public const string Manage = "job_manage";

    /// <summary>Lists the speaker's jobs (S1, Task 5).</summary>
    public const string List = "jobs_list";

    /// <summary>Returns a gated job's stored check output, as the first step of its turn (S1, Task 8b).</summary>
    public const string Check = "job_check";

    /// <summary>
    /// The id of the one <see cref="Check"/> call a gated job's turn makes at its first step, which the harness decides with no model call.
    /// It is stored, run and answered as any call is, but never sent to a provider: the prompt shows that step as context
    /// (<see cref="IsCheckStep"/>).
    /// </summary>
    public const string CheckCallId = "job_check_1";

    /// <summary>
    /// Whether <paramref name="step"/> is the first step of a gated job's turn, which the harness decided with no model call: step 1, no
    /// text, and exactly one call, of <see cref="Check"/>. No model made that call, so the prompt never shows it as one: a provider can
    /// refuse a tool call it did not make (DeepSeek's thinking mode wants each call's reasoning passed back, and this one has none).
    /// Whatever its id: <see cref="CheckCallId"/>, or the placeholder a step's calls are stored under when the held secrets can't be
    /// listed. A gated turn's step 1 is never a model's, and no other turn is offered <see cref="Check"/>; a <see cref="Check"/> call a
    /// model makes at a later step, or beside text, is shown as the call it is.
    /// </summary>
    public static bool IsCheckStep(Meshstead.Rooms.TurnStepRecord step) =>
        step is { Step: 1, Text: null or "", Calls: [{ Tool: Check }] };

    /// <summary>The whole reply, once trimmed, of a job's turn that has nothing to say: nothing is posted.</summary>
    public const string Silent = "[SILENT]";

    /// <summary>Why a job's turn that replied <see cref="Silent"/> passed (<c>TurnPassed.Reason</c>).</summary>
    public const string SilentReason = "silent";

    /// <summary>
    /// The tools a job's turn is never offered: a job cannot make or widen jobs, and skills are learned from a person's own turns.
    /// </summary>
    public static readonly IReadOnlySet<string> NotForJobs = new HashSet<string>(StringComparer.Ordinal) { Manage, SkillTools.Manage, MemoryTools.Save, MemoryTools.Forget, "network_allow_endpoints", "ssh_key_generate" };

    /// <summary>
    /// What a turn may be offered from <paramref name="tools"/>: all of them, unless a job set it going
    /// (<see cref="Initiators.ByJob"/>, which counts a malformed job initiator too), when <see cref="NotForJobs"/> are taken out; and
    /// <see cref="Check"/> only to a turn a job's check woke (<paramref name="gated"/>, a job's turn whose trigger is gated), whatever an
    /// admin ticked, since only that turn has a check output to read.
    /// </summary>
    public static IReadOnlyList<ToolDefinition> OfferedTo(IReadOnlyList<ToolDefinition> tools, IReadOnlyList<Initiator> initiatedBy,
        bool gated = false)
    {
        var byJob = Initiators.ByJob(initiatedBy);
        return [.. tools.Where(t => !(byJob && NotForJobs.Contains(t.Name)) && (t.Name != Check || byJob && gated))];
    }

    /// <summary>
    /// Whether a turn is a gated job's (<see cref="OfferedTo"/>'s <c>gated</c>): a job set it going and its trigger is a job's trigger
    /// posted for news its check found (<c>JobPost.Gated</c>).
    /// </summary>
    public static bool IsGated(Meshstead.Rooms.MessageRecord trigger, IReadOnlyList<Initiator> initiatedBy) =>
        Initiators.ByJob(initiatedBy) && trigger is { AuthorKind: Meshstead.Rooms.AuthorKind.Job, Job: { Part: Meshstead.Rooms.JobPart.Trigger, Gated: true } };

    /// <summary>
    /// Whether the turn is in its speaker's own private chat with its agent, heard by them alone: the one place the job tools work (spec §3),
    /// so no card or list shows one person's jobs to anyone else. The room's id and the audience, as the skills' private reach is decided
    /// (<c>SkillUse.PrivatePerson</c>): no route adds anyone to a private room, and a turn someone else hears is never treated as one. Here,
    /// beside the tools' names, because the tools module sees no room type.
    /// </summary>
    public static bool InPrivateChat(TurnContext ctx) =>
        ctx.Room.Value == Meshstead.Rooms.Room.PrivateRoomId(ctx.Speaker, ctx.Agent) && ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker);

    /// <summary>
    /// The owner's own words (friction slice 2, owner ruling 2026-11-18): the turn is in its speaker's private chat with this agent, heard by
    /// them alone (<see cref="InPrivateChat"/>), and is their own message (<see cref="Initiators.BySpeaker"/>). Never a job's run, an agent's
    /// turn or another person's message; never a shared room, so never a listening turn (only a shared room has one) or a wider audience.
    /// Only such a turn may change a plain job (<c>job_manage</c>), or keep a skill after outside content (<c>skill_manage</c>), with no card.
    /// </summary>
    public static bool InPrivateChatBySpeaker(TurnContext ctx) => InPrivateChat(ctx) && Initiators.BySpeaker(ctx.InitiatedBy, ctx.Speaker);

    /// <summary>
    /// Whether a job's turn's reply says it has nothing to say: the reply with its leading and trailing whitespace trimmed is exactly
    /// <see cref="Silent"/>. No other matching: "[SILENT] x" and "ok [SILENT]" are replies, and are posted.
    /// </summary>
    public static bool IsSilent(string? reply) => reply is not null && reply.Trim() == Silent;
}
