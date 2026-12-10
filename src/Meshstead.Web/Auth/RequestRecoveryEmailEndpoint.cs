using Marten;
using Meshstead.Auth;
using Meshstead.Core.SystemMail;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Auth;

public sealed record RequestRecoveryEmail(string EmailOrName);

public sealed record RecoveryRequested(string Message);

public sealed record RecoveryTarget(
    Person? Person,
    Organization? Org,
    SystemEmailSetting? SystemEmail,
    OidcProviderConfig? Oidc,
    bool CooldownActive);

public static class RequestRecoveryEmailEndpoint
{
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);
    private const string GenericMessage = "If an eligible account matches, a recovery email has been sent.";

    public static async Task<RecoveryTarget> LoadAsync(
        RequestRecoveryEmail? cmd,
        IQuerySession session,
        UserManager<MeshsteadUser> users,
        TimeProvider clock,
        CancellationToken ct)
    {
        var raw = cmd?.EmailOrName?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return new RecoveryTarget(null, null, null, null, false);

        Person? person = null;
        if (Person.IsValidEmail(raw))
        {
            var byEmail = await session.Query<Person>()
                .Where(p => p.Email != null && p.Email.Equals(raw, StringComparison.OrdinalIgnoreCase))
                .ToListAsync(ct);
            if (byEmail.Count == 1)
                person = byEmail[0];
        }

        if (person is null)
        {
            var user = await users.FindByNameAsync(SignInRules.Normalize(raw));
            if (user is not null)
                person = await session.LoadAsync<Person>(user.PersonId, ct);
        }

        if (person is null)
        {
            var byName = await session.Query<Person>()
                .Where(p => p.DisplayName.Equals(raw, StringComparison.OrdinalIgnoreCase))
                .ToListAsync(ct);
            if (byName.Count == 1)
                person = byName[0];
        }

        if (person is null)
            return new RecoveryTarget(null, null, null, null, false);

        var cutoffExpiresAt = clock.GetUtcNow() + Invite.RecoveryLifetime - Cooldown;
        var batch = session.CreateBatchQuery();
        var orgTask = batch.Load<Organization>(person.OrgId);
        var settingTask = batch.Load<SystemEmailSetting>(person.OrgId);
        var oidcTask = batch.Load<OidcProviderConfig>(person.OrgId);
        var recentRecoveryTask = batch.Query<Invite>()
            .Any(i => i.PersonId == person.Id
                && i.IsRecovery
                && i.UsedAt == null
                && i.ExpiresAt > cutoffExpiresAt);
        await batch.Execute(ct);

        return new RecoveryTarget(
            person,
            await orgTask,
            await settingTask,
            await oidcTask,
            await recentRecoveryTask);
    }

    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/auth/recovery/request")]
    public static (RecoveryRequested, IEnumerable<IMartenOp>, OutgoingMessages) Post(
        RequestRecoveryEmail? cmd,
        [NotBody] RecoveryTarget target,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var response = new RecoveryRequested(GenericMessage);

        if (target.Person is not { HasLogin: true, DisabledAt: null } person
            || !Person.IsValidEmail(person.Email)
            || target.SystemEmail is not { Enabled: true }
            || target.Oidc is { IsEffectiveSsoOnly: true }
            || target.CooldownActive)
        {
            return (response, [], []);
        }

        var now = clock.GetUtcNow();
        var invite = Invite.Issue(person.Id, now, isRecovery: true);
        var baseUrl = publicUrl.Value.ToString().TrimEnd('/');
        var link = $"{baseUrl}/register?code={Uri.EscapeDataString(invite.Id)}";
        var orgName = target.Org?.Name ?? "Meshstead";

        var ops = new List<IMartenOp>
        {
            MartenOps.DeleteWhere<Invite>(i => i.PersonId == person.Id && i.IsRecovery && i.UsedAt == null),
            MartenOps.Insert(invite),
            MartenOps.Insert(OrgAudit.Of(person.OrgId, OrgAuditKind.RecoveryInviteIssued, person.Id, now, subject: person.Id)),
        };

        var outgoing = new OutgoingMessages();
        outgoing.Add(new SendSystemEmail(
            person.OrgId,
            person.Email!.Trim(),
            $"[{orgName}] Account recovery link",
            $"Use this one-time link to recover access to your {orgName} account:\n\n{link}\n\nThis link expires in 1 hour. If you did not request account recovery, you can ignore this email.",
            "recovery"));

        return (response, ops, outgoing);
    }
}
