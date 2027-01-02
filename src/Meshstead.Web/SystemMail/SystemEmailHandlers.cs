using System.Text;
using JasperFx.Core;
using Marten;
using Marten.Patching;
using Meshstead.Core.SystemMail;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.SystemMail;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.SystemMail;

public static class SendSystemEmailHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<SystemEmailTransientException>()
            .RetryWithCooldown(100.Milliseconds(), 500.Milliseconds())
            .Then.ScheduleRetry(1.Minutes(), 5.Minutes(), 15.Minutes())
            .Then.MoveToErrorQueue();

    public static async Task Handle(
        SendSystemEmail msg,
        IQuerySession session,
        ISecretProtector protector,
        InternalDestinations destinations,
        ISystemEmailSender sender,
        ILogger<SendSystemEmail> logger,
        CancellationToken ct)
    {
        var setting = await session.LoadAsync<SystemEmailSetting>(msg.OrgId, ct);
        if (setting is null || !setting.Enabled)
            return;

        if (!Person.IsValidEmail(msg.ToEmail) || !Person.IsValidEmail(setting.FromAddress) || string.IsNullOrWhiteSpace(setting.Host))
        {
            logger.LogWarning("Skipping system email ({Category}) for org {OrgId}: invalid sender or recipient configuration.",
                msg.Category ?? "general", msg.OrgId);
            return;
        }

        string? password = null;
        if (!string.IsNullOrEmpty(setting.PasswordProtected))
        {
            if (!protector.TryUnprotect(setting.PasswordProtected, out var plain))
            {
                logger.LogWarning("Skipping system email ({Category}) for org {OrgId}: saved SMTP password could not be decrypted.",
                    msg.Category ?? "general", msg.OrgId);
                return;
            }
            password = plain;
        }

        var config = new SystemEmailConfig(
            setting.Host,
            setting.Port,
            setting.UseImplicitTls,
            setting.RequireStartTls,
            setting.Username,
            password,
            setting.FromAddress,
            setting.FromName);

        IReadOnlyList<ApprovedDestination> approved =
            await destinations.FindAsync(new OrgId(msg.OrgId), setting.Host, setting.Port, ct) is { Addresses.Count: > 0 } entry
                ? [ApprovedDestination.Of(entry)]
                : [];

        var result = await sender.SendAsync(
            config,
            new SystemEmailMessage(msg.ToEmail.Trim(), msg.Subject, msg.Body),
            approved,
            ct);

        if (!result.Succeeded)
        {
            logger.LogWarning("System email delivery failed ({Category}) for org {OrgId}: {Error}",
                msg.Category ?? "general", msg.OrgId, result.Error ?? "unknown error");
        }
    }
}

public static class NotifySecurityEventHandler
{
    [Transactional]
    public static async Task<OutgoingMessages> Handle(
        NotifySecurityEvent msg,
        IQuerySession session,
        PublicUrl publicUrl,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var settingTask = batch.Load<SystemEmailSetting>(msg.OrgId);
        var personTask = batch.Load<Person>(msg.PersonId);
        var orgTask = batch.Load<Organization>(msg.OrgId);
        await batch.Execute(ct);

        var setting = await settingTask;
        var person = await personTask;
        if (setting is null || !setting.Enabled || person is null || person.DisabledAt is not null)
            return [];

        var orgName = (await orgTask)?.Name ?? "Meshstead";
        var baseUrl = publicUrl.Value.ToString().TrimEnd('/');
        var (subject, detail) = DescribeEvent(msg.Kind, orgName);
        var body = $"{detail}\n\nIf you did not make this change, contact your {orgName} administrator immediately.\n\n{baseUrl}/settings/account?tab=sign-in";

        var outgoing = new OutgoingMessages();
        if (msg.Kind == SecurityAlertKind.EmailChanged)
        {
            if (Person.IsValidEmail(msg.OldEmail))
                outgoing.Add(new SendSystemEmail(msg.OrgId, msg.OldEmail!.Trim(), subject, body, "security-alert"));

            if (Person.IsValidEmail(person.Email)
                && !string.Equals(person.Email!.Trim(), msg.OldEmail?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                outgoing.Add(new SendSystemEmail(msg.OrgId, person.Email!.Trim(), subject, body, "security-alert"));
            }
        }
        else if (Person.IsValidEmail(person.Email))
        {
            outgoing.Add(new SendSystemEmail(msg.OrgId, person.Email!.Trim(), subject, body, "security-alert"));
        }

        return outgoing;
    }

    private static (string Subject, string Detail) DescribeEvent(SecurityAlertKind kind, string orgName) => kind switch
    {
        SecurityAlertKind.PasswordSet => ($"[{orgName}] Password added or changed", "A password was set or updated on your account."),
        SecurityAlertKind.PasswordRemoved => ($"[{orgName}] Password removed", "The password was removed from your account."),
        SecurityAlertKind.PasskeyAdded => ($"[{orgName}] Passkey added", "A new passkey was added to your account."),
        SecurityAlertKind.PasskeyRemoved => ($"[{orgName}] Passkey removed", "A passkey was removed from your account."),
        SecurityAlertKind.EmailChanged => ($"[{orgName}] Account email updated", "The email address on your account was changed."),
        SecurityAlertKind.RecoveryCompleted => ($"[{orgName}] Account recovery completed", "Your account recovery sign-in was completed."),
        SecurityAlertKind.DevicePaired => ($"[{orgName}] New personal device paired", "A new meshstead-node companion device was paired to your account. If you did not pair this device, revoke it immediately in Settings → Devices."),
        SecurityAlertKind.TotpEnabled => ($"[{orgName}] Two-factor authentication enabled", "Two-factor authentication (TOTP) was enabled for your password sign-in."),
        SecurityAlertKind.TotpDisabled => ($"[{orgName}] Two-factor authentication disabled", "Two-factor authentication (TOTP) was disabled on your account."),
        SecurityAlertKind.TotpRecoveryCodesRegenerated => ($"[{orgName}] Two-factor recovery codes regenerated", "New recovery codes were generated for your account. Your previous recovery codes no longer work."),
        SecurityAlertKind.TotpResetByAdmin => ($"[{orgName}] Two-factor authentication reset by administrator", "An administrator reset two-factor authentication on your account and signed out your active sessions."),
        _ => ($"[{orgName}] Account security update", "A security change occurred on your account."),
    };
}

public static class SendAdminOperationalAlertHandler
{
    private static readonly TimeSpan Cooldown = TimeSpan.FromHours(1);

    public static async Task<OutgoingMessages> Handle(
        SendAdminOperationalAlert msg,
        IDocumentSession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cooldownId = AdminAlertCooldown.Key(msg.OrgId, msg.Kind);
        var batch = session.CreateBatchQuery();
        var settingTask = batch.Load<SystemEmailSetting>(msg.OrgId);
        var cooldownTask = batch.Load<AdminAlertCooldown>(cooldownId);
        var adminsTask = batch.Query<Person>()
            .Where(p => p.OrgId == msg.OrgId && p.Role == OrgRole.Admin && p.DisabledAt == null && p.Email != null)
            .ToList();
        await batch.Execute(ct);

        var setting = await settingTask;
        if (setting is null || !setting.Enabled)
            return [];

        var now = clock.GetUtcNow();
        var existing = await cooldownTask;
        if (existing is not null && now - existing.LastSentAt < Cooldown)
            return [];

        var admins = (await adminsTask)
            .Where(p => Person.IsValidEmail(p.Email))
            .ToList();
        if (admins.Count == 0)
            return [];

        session.Store(new AdminAlertCooldown
        {
            Id = cooldownId,
            OrgId = msg.OrgId,
            Kind = msg.Kind,
            LastSentAt = now,
        });

        var outgoing = new OutgoingMessages();
        foreach (var admin in admins)
            outgoing.Add(new SendSystemEmail(msg.OrgId, admin.Email!.Trim(), msg.Subject, msg.Body, "admin-alert"));

        return outgoing;
    }
}

public static class SweepOfflineEmailDigestsHandler
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromHours(1);

    [Transactional]
    public static async Task<OutgoingMessages> Handle(
        SweepOfflineEmailDigests cmd,
        IQuerySession session,
        ConnectionRegistry registry,
        CancellationToken ct)
    {
        var enabledOrgs = await session.Query<SystemEmailSetting>()
            .Where(s => s.Enabled)
            .Select(s => s.OrgId)
            .ToListAsync(ct);
        if (enabledOrgs.Count == 0)
            return [];

        var orgIds = enabledOrgs.ToArray();
        var candidates = await session.Query<Person>()
            .Where(p => orgIds.Contains(p.OrgId) && p.EmailDigestEnabled && p.DisabledAt == null && p.Email != null)
            .ToListAsync(ct);

        var outgoing = new OutgoingMessages();
        foreach (var person in candidates)
        {
            if (!Person.IsValidEmail(person.Email))
                continue;
            if (registry.IsOnline(new PersonId(person.Id)))
                continue;
            if (person.LastOfflineDigestSentAt is { } last && cmd.Occurrence - last < MinInterval)
                continue;

            outgoing.Add(new SendPersonOfflineDigest(person.OrgId, person.Id, cmd.Occurrence));
        }

        return outgoing;
    }
}

public static class SendPersonOfflineDigestHandler
{
    private const int MaxDigestItems = 20;

    public static async Task<OutgoingMessages> Handle(
        SendPersonOfflineDigest cmd,
        IDocumentSession session,
        ConnectionRegistry registry,
        PublicUrl publicUrl,
        CancellationToken ct)
    {
        if (registry.IsOnline(new PersonId(cmd.PersonId)))
            return [];

        var batch = session.CreateBatchQuery();
        var settingTask = batch.Load<SystemEmailSetting>(cmd.OrgId);
        var personTask = batch.Load<Person>(cmd.PersonId);
        var orgTask = batch.Load<Organization>(cmd.OrgId);
        await batch.Execute(ct);

        var setting = await settingTask;
        var person = await personTask;
        if (setting is null
            || !setting.Enabled
            || person is null
            || person.DisabledAt is not null
            || !person.EmailDigestEnabled
            || !Person.IsValidEmail(person.Email))
        {
            return [];
        }

        var since = person.LastOfflineDigestSentAt ?? cmd.AsOf.AddHours(-24);
        var deliveries = await session.Query<Meshstead.Delivery.Delivery>()
            .Where(d => d.OrgId == cmd.OrgId && d.PersonId == cmd.PersonId && d.CreatedAt > since && d.CreatedAt <= cmd.AsOf)
            .OrderByDescending(d => d.CreatedAt)
            .Take(MaxDigestItems)
            .ToListAsync(ct);

        if (deliveries.Count == 0)
            return [];

        var orgName = (await orgTask)?.Name ?? "Meshstead";
        var baseUrl = publicUrl.Value.ToString().TrimEnd('/');
        var sb = new StringBuilder();
        sb.AppendLine($"Here is what you missed while away from {orgName}:");
        sb.AppendLine();
        foreach (var item in deliveries)
        {
            sb.AppendLine($"- {item.Title}");
            if (!string.IsNullOrWhiteSpace(item.Body))
                sb.AppendLine($"  {item.Body}");
            if (!string.IsNullOrWhiteSpace(item.Url))
                sb.AppendLine($"  {baseUrl}{item.Url}");
            sb.AppendLine();
        }
        sb.AppendLine($"Manage digest settings: {baseUrl}/settings/account?tab=notifications");

        session.Patch<Person>(cmd.PersonId).Set(p => p.LastOfflineDigestSentAt, cmd.AsOf);

        var subject = deliveries.Count == 1
            ? $"[{orgName}] 1 unread update while you were away"
            : $"[{orgName}] {deliveries.Count} unread updates while you were away";

        return [new SendSystemEmail(cmd.OrgId, person.Email!.Trim(), subject, sb.ToString(), "offline-digest")];
    }
}
