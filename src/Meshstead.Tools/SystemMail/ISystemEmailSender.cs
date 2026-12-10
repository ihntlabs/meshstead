using Meshstead.Tools;

namespace Meshstead.Tools.SystemMail;

public sealed record SystemEmailConfig(
    string Host,
    int Port,
    bool UseImplicitTls,
    bool RequireStartTls,
    string? Username,
    string? Password,
    string FromAddress,
    string? FromName);

public sealed record SystemEmailMessage(
    string ToEmail,
    string Subject,
    string Body);

public sealed record SystemEmailSendResult(bool Succeeded, string? Error);

public sealed class SystemEmailTransientException(string message, Exception? inner = null)
    : Exception(message, inner);

public interface ISystemEmailSender
{
    Task<SystemEmailSendResult> SendAsync(
        SystemEmailConfig config,
        SystemEmailMessage message,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct);
}
