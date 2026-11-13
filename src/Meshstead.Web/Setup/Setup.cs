using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Setup;

public sealed record SetupOrg(string Token, string OrgName, string AdminDisplayName);

public sealed record SetupCompleted(Guid PersonId, string InviteCode) : CreationResponse("/api/people/" + PersonId);

public static class SetupEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(SetupOrg cmd, IQuerySession session, SetupToken token, CancellationToken ct)
    {
        if (await session.Query<Organization>().AnyAsync(ct))
            return new ProblemDetails { Status = 409, Title = "Setup has already been completed." };
        if (!token.Matches(cmd.Token))
            return new ProblemDetails { Status = 403, Title = "The setup token is not valid." };
        if (Names.Invalid(cmd.OrgName) || Names.Invalid(cmd.AdminDisplayName))
            return new ProblemDetails { Status = 400, Title = "Your organization's name and your own are required (up to 100 characters each)." };
        return WolverineContinue.NoProblems;
    }

    [AllowAnonymous]
    [WolverinePost("/api/setup")]
    public static SetupCompleted Post(SetupOrg cmd, IDocumentSession session, SetupToken token, TimeProvider clock)
    {
        var org = new Organization { Id = Guid.NewGuid(), Name = cmd.OrgName.Trim(), Preset = VisibilityPreset.Open };
        var admin = new Person
        {
            Id = Guid.NewGuid(),
            OrgId = org.Id,
            DisplayName = cmd.AdminDisplayName.Trim(),
            Role = OrgRole.Admin,
            CreatedAt = clock.GetUtcNow(),
        };
        var invite = Invite.Issue(admin.Id, clock.GetUtcNow());

        session.Insert(new SetupLock());
        session.Insert(org);
        session.Insert(admin);
        session.Insert(invite);
        token.Consume();

        return new SetupCompleted(admin.Id, invite.Id);
    }
}
