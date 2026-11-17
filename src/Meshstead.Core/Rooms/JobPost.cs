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
/// person the job acts for, and the job's name when it was posted, so an old post keeps the name it had.
/// </summary>
public sealed record JobPost(JobPart Part, Guid ActsFor, string Name);

/// <summary>How a job's message is read, decided by its stored <see cref="JobPost.Part"/>, never by its text.</summary>
public static class JobPosts
{
    /// <summary>A job's trigger: its owner's instruction, as confirmed on the card.</summary>
    public static bool IsTrigger(MessageRecord m) => m is { AuthorKind: AuthorKind.Job, Job.Part: JobPart.Trigger };

    /// <summary>
    /// A job's message that is not its trigger (an output post or a notice), or a job's message whose part is missing: outside
    /// content, never anyone's words. When in doubt it is outside.
    /// </summary>
    public static bool IsOutside(MessageRecord m) => m.AuthorKind == AuthorKind.Job && !IsTrigger(m);

    /// <summary>How a job's message is named to people: "Scheduled · {name}", or "Scheduled" when it has no name.</summary>
    public static string Label(JobPost? job) => string.IsNullOrWhiteSpace(job?.Name) ? "Scheduled" : $"Scheduled · {job.Name.Trim()}";
}
