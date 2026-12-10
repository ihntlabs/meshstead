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

public sealed record MyEmailView(string? Email, bool SystemEmailConfigured);

public sealed record UpdateMyEmail(string? Email);

public sealed record EmailDigestPreference(bool Enabled, bool EmailSet, bool SystemEmailConfigured);

public sealed record UpdateEmailDigestPreference(bool Enabled);

public static class GetMyEmailEndpoint
{
    [WolverineGet("/api/me/email")]
    public static async Task<MyEmailView> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var setting = await session.LoadAsync<SystemEmailSetting>(caller.OrgId, ct);
        return new MyEmailView(caller.Email, setting is { Enabled: true });
    }
}

public static class PutMyEmailEndpoint
{
    public static Task<SystemEmailSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<SystemEmailSetting>(caller.OrgId, ct);

    public static ProblemDetails Validate(UpdateMyEmail? cmd, HttpContext context, TimeProvider clock)
    {
        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);

        if (!string.IsNullOrWhiteSpace(cmd?.Email) && !Person.IsValidEmail(cmd.Email))
            return Refusals.BadRequest("Please enter a valid email address.");

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/me/email")]
    public static (MyEmailView, IStorageAction<Person>, OutgoingMessages) Put(
        UpdateMyEmail? cmd,
        [NotBody] Person caller,
        [NotBody] SystemEmailSetting? setting)
    {
        var previousEmail = caller.Email;
        var nextEmail = string.IsNullOrWhiteSpace(cmd?.Email) ? null : cmd.Email.Trim();
        caller.Email = nextEmail;

        var outgoing = new OutgoingMessages();
        if (!string.Equals(previousEmail, nextEmail, StringComparison.OrdinalIgnoreCase))
            outgoing.Add(new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.EmailChanged, previousEmail));

        return (
            new MyEmailView(caller.Email, setting is { Enabled: true }),
            Storage.Store(caller),
            outgoing);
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
