using Meshstead.Tools;
using Meshstead.Tools.SystemMail;

namespace Meshstead.Web.Tests.Fakes;

public sealed record SentSystemEmail(
    SystemEmailConfig Config,
    SystemEmailMessage Message,
    IReadOnlyList<ApprovedDestination> Destinations);

public sealed class FakeSystemEmailSender : ISystemEmailSender
{
    private readonly Lock _lock = new();
    private readonly List<SentSystemEmail> _sent = [];

    public bool ThrowTransient { get; set; }
    public string? FailWith { get; set; }

    public IReadOnlyList<SentSystemEmail> Sent
    {
        get { lock (_lock) return [.. _sent]; }
    }

    public Task<SystemEmailSendResult> SendAsync(
        SystemEmailConfig config,
        SystemEmailMessage message,
        IReadOnlyList<ApprovedDestination> destinations,
        CancellationToken ct)
    {
        if (ThrowTransient)
            throw new SystemEmailTransientException("Simulated transient SMTP error.");
        if (FailWith is not null)
            return Task.FromResult(new SystemEmailSendResult(false, FailWith));

        lock (_lock)
            _sent.Add(new SentSystemEmail(config, message, destinations));

        return Task.FromResult(new SystemEmailSendResult(true, null));
    }

    public void Reset()
    {
        lock (_lock) _sent.Clear();
        ThrowTransient = false;
        FailWith = null;
    }
}
