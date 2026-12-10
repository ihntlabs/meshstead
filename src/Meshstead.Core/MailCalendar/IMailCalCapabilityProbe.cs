namespace Meshstead.MailCalendar;

/// <summary>
/// Non-secret summary of a mail/calendar account eligible for a turn.
/// <see cref="DisplayAddress"/> is null when the account is a personal account in a shared room that has not yet been
/// approved for that turn, so private email addresses are not placed into shared-room prompts ahead of approval.
/// </summary>
public sealed record MailCalAccountSummary(
    string Label,
    MailCalAccountScope Scope,
    string? AgentId,
    string? DisplayAddress,
    bool SupportsMail,
    bool SupportsCalendar,
    bool RequiresSharedRoomApproval,
    MailAccessMode MailAccessMode = MailAccessMode.Full);

/// <summary>Mail and calendar capabilities eligible for the current turn.</summary>
public sealed record MailCalAvailability(
    bool HasMail,
    bool HasCalendar,
    IReadOnlyList<MailCalAccountSummary> Accounts)
{
    public static readonly MailCalAvailability None = new(false, false, []);

    public bool CanDraftMail => Accounts.Any(a => a.SupportsMail && a.MailAccessMode != MailAccessMode.ReadOnly);
    public bool CanSendMail => Accounts.Any(a => a.SupportsMail && a.MailAccessMode == MailAccessMode.Full);
}

/// <summary>
/// Determines which mail and calendar accounts are eligible for a given <see cref="TurnContext"/> so
/// <c>DecideNextHandler</c> offers only usable tool groups and <c>PromptBuilder</c> lists available accounts.
/// </summary>
public interface IMailCalCapabilityProbe
{
    Task<MailCalAvailability> ForTurnAsync(TurnContext ctx, CancellationToken ct);
}
