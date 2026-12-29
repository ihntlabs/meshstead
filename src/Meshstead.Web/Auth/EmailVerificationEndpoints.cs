using Marten;
using Meshstead.Core.SystemMail;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Auth;

internal static class EmailVerificationHelper
{
    public static SendSystemEmail BuildVerificationEmail(
        Guid orgId,
        string? orgName,
        string toEmail,
        string token,
        PublicUrl publicUrl)
    {
        var org = string.IsNullOrWhiteSpace(orgName) ? "Meshstead" : orgName.Trim();
        var baseUrl = publicUrl.Value.ToString().TrimEnd('/');
        var link = $"{baseUrl}/verify-email?token={Uri.EscapeDataString(token)}";
        return new SendSystemEmail(
            orgId,
            toEmail.Trim(),
            $"[{org}] Verify your email address",
            $"Confirm your email address for {org} on Meshstead:\n\n{link}\n\nThis link expires in 24 hours. If you didn't request this, you can ignore this email.",
            "email-verification");
    }
}

public sealed record ResendVerificationContext(SystemEmailSetting? Setting, Organization? Org, bool CooldownActive);

public static class ResendEmailVerificationEndpoint
{
    public static async Task<ResendVerificationContext> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - EmailVerificationToken.ResendCooldown;
        var batch = session.CreateBatchQuery();
        var settingTask = batch.Load<SystemEmailSetting>(caller.OrgId);
        var orgTask = batch.Load<Organization>(caller.OrgId);
        var cooldownTask = batch.Query<EmailVerificationToken>()
            .Any(t => t.PersonId == caller.Id && t.UsedAt == null && t.CreatedAt > cutoff);
        await batch.Execute(ct);
        return new(await settingTask, await orgTask, await cooldownTask);
    }

    public static ProblemDetails Validate(
        [NotBody] Person caller,
        [NotBody] ResendVerificationContext loaded)
    {
        if (loaded.Setting is not { Enabled: true })
            return Refusals.BadRequest("System email (SMTP) is not configured yet.");

        var targetEmail = caller.PendingEmail ?? (caller.EmailVerifiedAt is null ? caller.Email : null);
        if (!Person.IsValidEmail(targetEmail))
            return Refusals.BadRequest("Your email address is already verified or no email is set.");

        if (loaded.CooldownActive)
        {
            return new ProblemDetails
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "A verification email was sent recently. Please wait a few minutes before requesting another.",
            };
        }

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/me/email/resend-verification"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Post(
        [NotBody] Person caller,
        [NotBody] ResendVerificationContext loaded,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var targetEmail = (caller.PendingEmail ?? caller.Email)!.Trim();
        var now = clock.GetUtcNow();
        var token = EmailVerificationToken.Issue(caller.OrgId, caller.Id, targetEmail, now);

        IMartenOp[] ops =
        [
            MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == caller.Id && t.Id != token.Id && t.UsedAt == null),
            MartenOps.Insert(token),
        ];
        OutgoingMessages outgoing =
        [
            EmailVerificationHelper.BuildVerificationEmail(caller.OrgId, loaded.Org?.Name, targetEmail, token.Id, publicUrl),
        ];
        return (ops, outgoing);
    }
}

public static class CancelPendingEmailEndpoint
{
    public static Task<SystemEmailSetting?> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.LoadAsync<SystemEmailSetting>(caller.OrgId, ct);

    [WolverineDelete("/api/me/email/pending")]
    public static (MyEmailView, IEnumerable<IMartenOp>) Delete(
        [NotBody] Person caller,
        [NotBody] SystemEmailSetting? setting)
    {
        if (caller.PendingEmail is null)
            return (MyEmailView.Of(caller, setting), []);

        caller.PendingEmail = null;
        IMartenOp[] ops =
        [
            MartenOps.Store(caller),
            MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == caller.Id && t.UsedAt == null),
        ];
        return (MyEmailView.Of(caller, setting), ops);
    }
}

public sealed record VerifyEmailRequest(string? Token);

public sealed record VerifyEmailResult(string Email);

public sealed record VerifyEmailTarget(EmailVerificationToken? Token, Person? Person, bool EmailTaken);

public static class VerifyEmailEndpoint
{
    private const string InvalidTokenTitle = "This verification link is invalid or has expired.";

    public static async Task<VerifyEmailTarget> LoadAsync(
        VerifyEmailRequest? cmd,
        IQuerySession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var raw = cmd?.Token?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return new(null, null, false);

        var token = await session.LoadAsync<EmailVerificationToken>(raw, ct);
        if (token is null || !token.IsUsableAt(clock.GetUtcNow()))
            return new(null, null, false);

        var batch = session.CreateBatchQuery();
        var personTask = batch.Load<Person>(token.PersonId);
        var takenTask = batch.Query<Person>()
            .Any(p => p.OrgId == token.OrgId
                && p.Id != token.PersonId
                && p.Email != null
                && p.Email.Equals(token.Email, StringComparison.OrdinalIgnoreCase));
        await batch.Execute(ct);

        var person = await personTask;
        if (person is null || person.OrgId != token.OrgId || person.DisabledAt is not null || person.ErasedAt is not null)
            return new(null, null, false);

        return new(token, person, await takenTask);
    }

    public static ProblemDetails Validate([NotBody] VerifyEmailTarget target)
    {
        if (target.Token is null || target.Person is null)
            return Refusals.BadRequest(InvalidTokenTitle);

        var matchesPending = string.Equals(target.Person.PendingEmail, target.Token.Email, StringComparison.OrdinalIgnoreCase);
        var matchesCurrent = string.Equals(target.Person.Email, target.Token.Email, StringComparison.OrdinalIgnoreCase);
        if (!matchesPending && !matchesCurrent)
            return Refusals.BadRequest(InvalidTokenTitle);

        if (target.EmailTaken)
            return Refusals.Conflict("That email address is already in use by another member.");

        return WolverineContinue.NoProblems;
    }

    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.InvitePolicy)]
    [WolverinePost("/api/auth/email/verify")]
    public static (VerifyEmailResult, IEnumerable<IMartenOp>, OutgoingMessages) Post(
        VerifyEmailRequest cmd,
        [NotBody] VerifyEmailTarget target,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var token = target.Token!;
        var person = target.Person!;
        var previousEmail = person.Email;
        var emailChanged = !string.Equals(previousEmail, token.Email, StringComparison.OrdinalIgnoreCase);

        token.UsedAt = now;
        person.Email = token.Email;
        person.EmailVerifiedAt = now;
        if (string.Equals(person.PendingEmail, token.Email, StringComparison.OrdinalIgnoreCase))
            person.PendingEmail = null;

        IMartenOp[] ops =
        [
            MartenOps.Update(token),
            MartenOps.Store(person),
            MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == person.Id && t.Id != token.Id && t.UsedAt == null),
        ];

        var outgoing = new OutgoingMessages();
        if (emailChanged)
            outgoing.Add(new NotifySecurityEvent(person.OrgId, person.Id, SecurityAlertKind.EmailChanged, previousEmail));

        return (new VerifyEmailResult(person.Email), ops, outgoing);
    }
}
