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
