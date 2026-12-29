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
    public static ProblemDetails Validate([NotBody] ReissueInviteTarget target)
    {
        if (target.Person is null)
            return Refusals.NotFound();
        if (target.Person.ErasedAt is not null)
            return Refusals.Conflict(UpdatePersonRoleEndpoint.ErasedAccountTitle);
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Issues a fresh invite and withdraws any unused ones in the endpoint's one commit, so a lost link stops working.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/people/{id}/invite")]
    public static (InviteIssued, IMartenOp, Insert<Invite>, OutgoingMessages) Post(
        Guid id,
        ReissueInviteRequest cmd,
        [NotBody] Person caller,
        [NotBody] ReissueInviteTarget target,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var sendEmail = cmd.SendEmail
            && target.Person is { } person
            && Person.IsValidEmail(person.Email)
            && target.SystemEmail is { Enabled: true };
        var (invite, inviteCode) = Invite.Issue(id, clock.GetUtcNow(), sentToEmail: sendEmail ? target.Person!.Email!.Trim() : null);
        var outgoing = new OutgoingMessages();
        if (sendEmail)
        {
            var orgName = target.Org?.Name ?? "Meshstead";
            var link = $"{publicUrl.Value.ToString().TrimEnd('/')}/register?code={Uri.EscapeDataString(inviteCode)}";
            outgoing.Add(new SendSystemEmail(
                caller.OrgId,
                target.Person!.Email!.Trim(),
                $"Your {orgName} invite link",
                $"{caller.DisplayName} sent you a new invite to {orgName} on Meshstead.\n\nAccept your invite here:\n{link}\n\nThis link expires in 72 hours.",
                "invite"));
        }

        return (new InviteIssued(id, inviteCode, sendEmail),
            MartenOps.DeleteWhere<Invite>(i => i.PersonId == id && i.UsedAt == null),
            Storage.Insert(invite),
            outgoing);
    }
}
