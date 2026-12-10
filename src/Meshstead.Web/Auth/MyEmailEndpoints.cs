using Marten;
using Meshstead.Core.SystemMail;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Auth;

public sealed record MyEmailView(string? Email, bool SystemEmailConfigured, bool EmailVerified, string? PendingEmail)
{
    public static MyEmailView Of(Person person, SystemEmailSetting? setting) =>
        new(
            person.Email,
            setting is { Enabled: true },
            person.EmailVerifiedAt is not null && !string.IsNullOrWhiteSpace(person.Email),
            person.PendingEmail);
}

public sealed record UpdateMyEmail(string? Email);

public sealed record EmailDigestPreference(bool Enabled, bool EmailSet, bool SystemEmailConfigured);

public sealed record UpdateEmailDigestPreference(bool Enabled);

public static class GetMyEmailEndpoint
{
    [WolverineGet("/api/me/email")]
    public static async Task<MyEmailView> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var setting = await session.LoadAsync<SystemEmailSetting>(caller.OrgId, ct);
        return MyEmailView.Of(caller, setting);
    }
}

public sealed record MyEmailUpdateContext(SystemEmailSetting? Setting, Organization? Org, bool EmailTaken);

public static class PutMyEmailEndpoint
{
    public static async Task<MyEmailUpdateContext> LoadAsync(UpdateMyEmail? cmd, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var nextEmail = string.IsNullOrWhiteSpace(cmd?.Email) ? null : cmd.Email.Trim();
        var batch = session.CreateBatchQuery();
        var settingTask = batch.Load<SystemEmailSetting>(caller.OrgId);
        var orgTask = batch.Load<Organization>(caller.OrgId);
        var takenTask = nextEmail is not null
            ? batch.Query<Person>().Any(p => p.OrgId == caller.OrgId && p.Id != caller.Id && p.Email != null && p.Email.Equals(nextEmail, StringComparison.OrdinalIgnoreCase))
            : null;
        await batch.Execute(ct);
        return new(await settingTask, await orgTask, takenTask is not null && await takenTask);
    }

    public static ProblemDetails Validate(UpdateMyEmail? cmd, [NotBody] MyEmailUpdateContext loaded, HttpContext context, TimeProvider clock)
    {
        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);

        if (!string.IsNullOrWhiteSpace(cmd?.Email) && !Person.IsValidEmail(cmd.Email))
            return Refusals.BadRequest("Please enter a valid email address.");

        if (loaded.EmailTaken)
            return Refusals.Conflict("That email address is already in use by another member.");

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/me/email")]
    public static (MyEmailView, IEnumerable<IMartenOp>, OutgoingMessages) Put(
        UpdateMyEmail? cmd,
        [NotBody] Person caller,
        [NotBody] MyEmailUpdateContext loaded,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var smtpEnabled = loaded.Setting is { Enabled: true };
        var previousEmail = caller.Email;
        var nextEmail = string.IsNullOrWhiteSpace(cmd?.Email) ? null : cmd.Email.Trim();
        var now = clock.GetUtcNow();

        var ops = new List<IMartenOp>();
        var outgoing = new OutgoingMessages();

        if (nextEmail is null)
        {
            var changed = previousEmail is not null || caller.PendingEmail is not null || caller.EmailVerifiedAt is not null;
            caller.Email = null;
            caller.EmailVerifiedAt = null;
            caller.PendingEmail = null;
            if (changed)
            {
                ops.Add(MartenOps.Store(caller));
                ops.Add(MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == caller.Id && t.UsedAt == null));
                if (previousEmail is not null)
                    outgoing.Add(new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.EmailChanged, previousEmail));
            }
            return (MyEmailView.Of(caller, loaded.Setting), ops, outgoing);
        }

        if (string.Equals(previousEmail, nextEmail, StringComparison.OrdinalIgnoreCase))
        {
            if (caller.EmailVerifiedAt is not null)
            {
                if (caller.PendingEmail is not null)
                {
                    caller.PendingEmail = null;
                    ops.Add(MartenOps.Store(caller));
                    ops.Add(MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == caller.Id && t.UsedAt == null));
                }
                return (MyEmailView.Of(caller, loaded.Setting), ops, outgoing);
            }

            if (smtpEnabled)
            {
                if (caller.PendingEmail is not null)
                {
                    caller.PendingEmail = null;
                    ops.Add(MartenOps.Store(caller));
                }
                var token = EmailVerificationToken.Issue(caller.OrgId, caller.Id, nextEmail, now);
                ops.Add(MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == caller.Id && t.Id != token.Id && t.UsedAt == null));
                ops.Add(MartenOps.Insert(token));
                outgoing.Add(EmailVerificationHelper.BuildVerificationEmail(caller.OrgId, loaded.Org?.Name, nextEmail, token.Id, publicUrl));
            }
            else if (caller.PendingEmail is not null)
            {
                caller.PendingEmail = null;
                ops.Add(MartenOps.Store(caller));
                ops.Add(MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == caller.Id && t.UsedAt == null));
            }

            return (MyEmailView.Of(caller, loaded.Setting), ops, outgoing);
        }

        if (!smtpEnabled)
        {
            caller.Email = nextEmail;
            caller.EmailVerifiedAt = null;
            caller.PendingEmail = null;
            ops.Add(MartenOps.Store(caller));
            ops.Add(MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == caller.Id && t.UsedAt == null));
            outgoing.Add(new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.EmailChanged, previousEmail));
            return (MyEmailView.Of(caller, loaded.Setting), ops, outgoing);
        }

        caller.PendingEmail = nextEmail;
        var verifyToken = EmailVerificationToken.Issue(caller.OrgId, caller.Id, nextEmail, now);
        ops.Add(MartenOps.Store(caller));
        ops.Add(MartenOps.DeleteWhere<EmailVerificationToken>(t => t.PersonId == caller.Id && t.Id != verifyToken.Id && t.UsedAt == null));
        ops.Add(MartenOps.Insert(verifyToken));
        outgoing.Add(EmailVerificationHelper.BuildVerificationEmail(caller.OrgId, loaded.Org?.Name, nextEmail, verifyToken.Id, publicUrl));

        return (MyEmailView.Of(caller, loaded.Setting), ops, outgoing);
    }
}

public static class GetMyEmailDigestEndpoint
{
    [WolverineGet("/api/me/email-digest")]
    public static async Task<EmailDigestPreference> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var setting = await session.LoadAsync<SystemEmailSetting>(caller.OrgId, ct);
        return new EmailDigestPreference(
            caller.EmailDigestEnabled,
            Person.IsValidEmail(caller.Email),
            setting is { Enabled: true });
    }
}

public static class PutMyEmailDigestEndpoint
{
    public static Task<SystemEmailSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<SystemEmailSetting>(caller.OrgId, ct);

    [WolverinePut("/api/me/email-digest")]
    public static (EmailDigestPreference, IStorageAction<Person>) Put(
        UpdateEmailDigestPreference cmd,
        [NotBody] Person caller,
        [NotBody] SystemEmailSetting? setting)
    {
        caller.EmailDigestEnabled = cmd.Enabled;
        return (
            new EmailDigestPreference(
                caller.EmailDigestEnabled,
                Person.IsValidEmail(caller.Email),
                setting is { Enabled: true }),
            Storage.Store(caller));
    }
}
