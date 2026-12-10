using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Core.SystemMail;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record ReissueInviteRequest(bool SendEmail = false);

public sealed record InviteIssued(Guid PersonId, string InviteCode, bool EmailSent = false);

public sealed record ReissueInviteTarget(Person? Person, SystemEmailSetting? SystemEmail, Organization? Org);

public static class ReissueInviteEndpoint
{
    public static async Task<ReissueInviteTarget> LoadAsync(Guid id, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var personTask = batch.Load<Person>(id);
        var emailTask = batch.Load<SystemEmailSetting>(caller.OrgId);
        var orgTask = batch.Load<Organization>(caller.OrgId);
        await batch.Execute(ct);

        var person = await personTask;
        if (person is null || person.OrgId != caller.OrgId)
            return new ReissueInviteTarget(null, null, null);

        return new ReissueInviteTarget(person, await emailTask, await orgTask);
    }

    /// <summary>
    /// Refuses with the fixed 404 (<see cref="Refusals.NotFound"/>) for a person who does not exist or belongs to another org (not
    /// told apart).
    /// </summary>
    public static ProblemDetails Validate([NotBody] ReissueInviteTarget target) =>
        target.Person is not null ? WolverineContinue.NoProblems : Refusals.NotFound();

    /// <summary>
    /// Issues a fresh invite and withdraws any unused ones in the endpoint's one commit, so a lost link stops working.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/people/{id}/invite")]
    public static async Task<(InviteIssued, IMartenOp, Insert<Invite>, OutgoingMessages)> Post(
        Guid id,
        HttpContext http,
        [NotBody] Person caller,
        [NotBody] ReissueInviteTarget target,
        PublicUrl publicUrl,
        TimeProvider clock,
        bool sendEmail = false)
    {
        if (!sendEmail && http.Request.HasJsonContentType() && http.Request.ContentLength is > 0 or null)
        {
            try
            {
                var body = await http.Request.ReadFromJsonAsync<ReissueInviteRequest>(http.RequestAborted);
                sendEmail = body?.SendEmail == true;
            }
            catch (System.Text.Json.JsonException)
            {
                // Empty or non-JSON body falls back to sendEmail = false for backwards compatibility.
            }
        }

        var invite = Invite.Issue(id, clock.GetUtcNow());
        var outgoing = new OutgoingMessages();
        var emailSent = false;
        if (sendEmail
            && target.Person is { } person
            && Person.IsValidEmail(person.Email)
            && target.SystemEmail is { Enabled: true })
        {
            var orgName = target.Org?.Name ?? "Meshstead";
            var link = $"{publicUrl.Value.ToString().TrimEnd('/')}/register?code={Uri.EscapeDataString(invite.Id)}";
            outgoing.Add(new SendSystemEmail(
                caller.OrgId,
                person.Email!.Trim(),
                $"Your {orgName} invite link",
                $"{caller.DisplayName} sent you a new invite to {orgName} on Meshstead.\n\nAccept your invite here:\n{link}\n\nThis link expires in 72 hours.",
                "invite"));
            emailSent = true;
        }

        return (new InviteIssued(id, invite.Id, emailSent),
            MartenOps.DeleteWhere<Invite>(i => i.PersonId == id && i.UsedAt == null),
            Storage.Insert(invite),
            outgoing);
    }
}
