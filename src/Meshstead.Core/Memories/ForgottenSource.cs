namespace Meshstead.Memories;

/// <summary>
/// Marks a source message as forgotten by an agent after a <see cref="LearnedMemory"/> citing it was deleted, so
/// concurrent or later learning runs do not resurrect it.
/// </summary>
public sealed class ForgottenSource
{
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public string Agent { get; set; } = "";
    public Guid MessageId { get; set; }
    public Guid ThreadId { get; set; }
    public DateTimeOffset At { get; set; }

    public static string IdFor(string agent, Guid message) => $"{agent}:{message:N}";
}
