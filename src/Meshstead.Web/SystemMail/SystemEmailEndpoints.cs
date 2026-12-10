using Marten;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Core.SystemMail;
using Meshstead.Tools;
using Meshstead.Tools.SystemMail;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.SystemMail;

public sealed record SystemEmailView(
    bool Enabled,
    string Host,
    int Port,
    bool UseImplicitTls,
    bool RequireStartTls,
    string? Username,
    bool PasswordSet,
    string FromAddress,
    string? FromName,
    DateTimeOffset? UpdatedAt)
{
    public static SystemEmailView From(SystemEmailSetting? s) => s is null
        ? new(false, "", 587, false, true, null, false, "", null, null)
        : new(
            s.Enabled,
            s.Host,
            s.Port,
            s.UseImplicitTls,
            s.RequireStartTls,
            s.Username,
            !string.IsNullOrEmpty(s.PasswordProtected),
            s.FromAddress,
            s.FromName,
            s.UpdatedAt == default ? null : s.UpdatedAt);
}

public sealed record PutSystemEmail(
    bool Enabled,
    string Host,
    int Port,
    bool UseImplicitTls,
    bool RequireStartTls,
    string? Username,
    string? Password,
    string FromAddress,
    string? FromName)
{
    public override string ToString() =>
        $"{nameof(PutSystemEmail)} {{ Enabled = {Enabled}, Host = {Host}, Port = {Port}, UseImplicitTls = {UseImplicitTls}, RequireStartTls = {RequireStartTls}, Username = {Username}, FromAddress = {FromAddress} }}";
}

public sealed record TestSystemEmail(string? ToEmail = null);

public sealed record TestSystemEmailResult(bool Ok, string? Error = null);

public static class GetSystemEmailEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/system-email")]
    public static async Task<SystemEmailView> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        SystemEmailView.From(await session.LoadAsync<SystemEmailSetting>(caller.OrgId, ct));
}

public static class PutSystemEmailEndpoint
{
    public static Task<SystemEmailSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<SystemEmailSetting>(caller.OrgId, ct);

    public static ProblemDetails Validate(PutSystemEmail cmd, [NotBody] SystemEmailSetting? existing)
    {
        if (cmd is null)
            return Refusals.BadRequest("Request body is required.");

        if (cmd.Port is < 1 or > 65535)
            return Refusals.BadRequest("SMTP port must be between 1 and 65535.");

        var host = cmd.Host?.Trim() ?? "";
        if (cmd.Enabled || host.Length > 0)
        {
            if (host.Length == 0 || host.Length > 255 || host.Any(char.IsWhiteSpace) || host.Any(char.IsControl))
                return Refusals.BadRequest("A valid SMTP host is required.");
        }

        var from = cmd.FromAddress?.Trim() ?? "";
        if (cmd.Enabled || from.Length > 0)
        {
            if (!Person.IsValidEmail(from))
                return Refusals.BadRequest("A valid From email address is required.");
        }

        if (!string.IsNullOrEmpty(cmd.FromName) && cmd.FromName.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return Refusals.BadRequest("From name contains invalid characters.");

        if (!string.IsNullOrEmpty(cmd.Username) && cmd.Username.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return Refusals.BadRequest("Username contains invalid characters.");

        var nextUsername = string.IsNullOrWhiteSpace(cmd.Username) ? null : cmd.Username.Trim();
        if (existing is not null
            && !string.IsNullOrEmpty(existing.PasswordProtected)
            && string.IsNullOrEmpty(cmd.Password)
            && nextUsername is not null)
        {
            var hostChanged = !string.Equals(existing.Host?.Trim() ?? "", host, StringComparison.OrdinalIgnoreCase);
            var portChanged = existing.Port != cmd.Port;
            var userChanged = !string.Equals(existing.Username?.Trim(), nextUsername, StringComparison.Ordinal);
            if (hostChanged || portChanged || userChanged)
                return Refusals.BadRequest("Re-enter the SMTP password when changing the host, port, or username.");
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/system-email")]
    public static (SystemEmailView, IStorageAction<SystemEmailSetting>, Insert<OrgAudit>) Put(
        PutSystemEmail cmd,
        [NotBody] SystemEmailSetting? existing,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var username = string.IsNullOrWhiteSpace(cmd.Username) ? null : cmd.Username.Trim();

        string? passwordProtected;
        if (username is null)
            passwordProtected = null;
        else if (!string.IsNullOrEmpty(cmd.Password))
            passwordProtected = protector.Protect(cmd.Password);
        else
            passwordProtected = existing?.PasswordProtected;

        var setting = existing ?? new SystemEmailSetting { OrgId = caller.OrgId };
        setting.Enabled = cmd.Enabled;
        setting.Host = cmd.Host?.Trim() ?? "";
        setting.Port = cmd.Port;
        setting.UseImplicitTls = cmd.UseImplicitTls;
        setting.RequireStartTls = !cmd.UseImplicitTls && cmd.RequireStartTls;
        setting.Username = username;
        setting.PasswordProtected = passwordProtected;
        setting.FromAddress = cmd.FromAddress?.Trim() ?? "";
        setting.FromName = string.IsNullOrWhiteSpace(cmd.FromName) ? null : cmd.FromName.Trim();
        setting.UpdatedAt = now;
        setting.UpdatedByPersonId = caller.Id;

        var audit = OrgAudit.Of(caller.OrgId, OrgAuditKind.SystemEmailUpdated, caller.Id, now);
        return (SystemEmailView.From(setting), Storage.Store(setting), Storage.Insert(audit));
    }
}

public static class TestSystemEmailEndpoint
{
    public static Task<SystemEmailSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<SystemEmailSetting>(caller.OrgId, ct);

    public static ProblemDetails Validate(TestSystemEmail? cmd, [NotBody] Person caller, [NotBody] SystemEmailSetting? setting)
    {
        if (setting is null || string.IsNullOrWhiteSpace(setting.Host) || !Person.IsValidEmail(setting.FromAddress))
            return Refusals.BadRequest("Configure SMTP host and From address before sending a test email.");

        var to = string.IsNullOrWhiteSpace(cmd?.ToEmail) ? caller.Email : cmd.ToEmail.Trim();
        if (!Person.IsValidEmail(to))
            return Refusals.BadRequest("Provide a valid recipient email address or set your own email first.");

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/system-email/test")]
    public static async Task<TestSystemEmailResult> Post(
        TestSystemEmail? cmd,
        [NotBody] Person caller,
        [NotBody] SystemEmailSetting setting,
        ISecretProtector protector,
        InternalDestinations destinations,
        ISystemEmailSender sender,
        CancellationToken ct)
    {
        string? password = null;
        if (!string.IsNullOrEmpty(setting.PasswordProtected))
        {
            if (!protector.TryUnprotect(setting.PasswordProtected, out var plain))
                return new TestSystemEmailResult(false, "Saved SMTP password could not be decrypted; re-enter it and save.");
            password = plain;
        }

        var to = string.IsNullOrWhiteSpace(cmd?.ToEmail) ? caller.Email!.Trim() : cmd.ToEmail.Trim();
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
            await destinations.FindAsync(new OrgId(caller.OrgId), setting.Host, setting.Port, ct) is { Addresses.Count: > 0 } entry
                ? [ApprovedDestination.Of(entry)]
                : [];

        try
        {
            var result = await sender.SendAsync(
                config,
                new SystemEmailMessage(
                    to,
                    "Meshstead system email test",
                    "This is a test email from your Meshstead instance confirming that system SMTP delivery works."),
                approved,
                ct);
            return new TestSystemEmailResult(result.Succeeded, result.Error);
        }
        catch (SystemEmailTransientException ex)
        {
            return new TestSystemEmailResult(false, ex.Message);
        }
    }
}
