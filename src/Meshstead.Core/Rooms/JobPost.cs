namespace Meshstead.Rooms;

/// <summary>
/// Which of a job's messages this is, told by this stored field and never by the text. Stored as a number: new members go at the
/// end. <see cref="Trigger"/>: the job's name and instruction, as its owner confirmed them, which starts the job's turn.
/// <see cref="Output"/>: what a job with no instruction posts (a check's output), outside content. <see cref="Notice"/>: a line
/// the job's machinery posts about the job itself. Only a trigger starts a turn.
/// </summary>
public enum JobPart { Trigger, Output, Notice }

/// <summary>
/// What a job's message (<see cref="AuthorKind.Job"/>, whose author id is the job's id) carries besides its text: its part, the
/// person the job acts for, and the job's name when it was posted, so an old post keeps the name it had. <paramref name="Gated"/>: a
/// trigger posted because the job's check found something new, whose turn's first step reads that check's output (<c>job_check</c>,
/// decided with no model call); false on every other post, and on a post from before it was kept. <paramref name="Fetch"/>: on a gated
/// trigger, the addresses of the job's check as they were stored (approved on the job's card) when the trigger was posted, which the
/// turn it starts may fetch as confirmed (<c>UrlProvenance.CheckAddresses</c>); a run keeps them however the job changes while it runs.
/// Null on every other post, and on a post from before it was kept. Never shown: the chat shows a post's part and name only.
/// </summary>
public sealed record JobPost(JobPart Part, Guid ActsFor, string Name, bool Gated = false, List<string>? Fetch = null);

/// <summary>How a job's message is read, decided by its stored <see cref="JobPost.Part"/>, never by its text.</summary>
public static class JobPosts
{
    /// <summary>A job's trigger, whoever it acts for: what a turn answers, as it answers a person's message.</summary>
    public static bool IsTrigger(MessageRecord m) => m is { AuthorKind: AuthorKind.Job, Job.Part: JobPart.Trigger };

    /// <summary>
    /// A job's trigger acting for <paramref name="speaker"/>, the person the turn reading it acts for: that person's own instruction,
    /// confirmed on the card, or written from the owner's own words in a clean private chat (friction slice 2). A trigger acting for anyone else is not (only a bug could put one in this
    /// person's history).
    /// </summary>
    public static bool IsInstructionFor(MessageRecord m, PersonId speaker) => IsTrigger(m) && m.Job!.ActsFor == speaker.Value;

    /// <summary>
    /// A job's message that is not <paramref name="speaker"/>'s own instruction (<see cref="IsInstructionFor"/>): an output post, a
    /// notice, a job's message whose part is missing, or a trigger acting for someone else. Outside content, never anyone's words.
    /// When in doubt it is outside.
    /// </summary>
    public static bool IsOutsideFor(MessageRecord m, PersonId speaker) => m.AuthorKind == AuthorKind.Job && !IsInstructionFor(m, speaker);

    /// <summary>How a job's message is named to people: "Scheduled · {name}", or "Scheduled" when it has no name.</summary>
    public static string Label(JobPost? job) => string.IsNullOrWhiteSpace(job?.Name) ? "Scheduled" : $"Scheduled · {job.Name.Trim()}";
}
