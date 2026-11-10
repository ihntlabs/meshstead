using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Porchlight.Circles;
using Wolverine.Http;

namespace Porchlight.Web.Setup;

public sealed record SetupCircle(string Token, string CircleName, string AdminDisplayName);

public sealed record SetupCompleted(Guid PersonId, string InviteCode) : CreationResponse("/api/people/" + PersonId);

public static class SetupEndpoint
{
    public static async Task<ProblemDetails> ValidateAsync(SetupCircle cmd, IQuerySession session, SetupToken token, CancellationToken ct)
    {
        if (await session.Query<Circle>().AnyAsync(ct))
            return new ProblemDetails { Status = 409, Title = "Setup has already been completed." };
        if (!token.Matches(cmd.Token))
            return new ProblemDetails { Status = 403, Title = "The setup token is not valid." };
        if (Names.Invalid(cmd.CircleName) || Names.Invalid(cmd.AdminDisplayName))
            return new ProblemDetails { Status = 400, Title = "Circle name and your name are required (up to 100 characters)." };
        return WolverineContinue.NoProblems;
    }

    [AllowAnonymous]
    [WolverinePost("/api/setup")]
    public static SetupCompleted Post(SetupCircle cmd, IDocumentSession session, SetupToken token, TimeProvider clock)
    {
        var circle = new Circle { Id = Guid.NewGuid(), Name = cmd.CircleName.Trim(), Preset = VisibilityPreset.Open };
        var admin = new Person
        {
            Id = Guid.NewGuid(),
            CircleId = circle.Id,
            DisplayName = cmd.AdminDisplayName.Trim(),
            Role = CircleRole.Admin,
        };
        var invite = Invite.Issue(admin.Id, clock.GetUtcNow());

        session.Insert(new SetupLock());
        session.Insert(circle);
        session.Insert(admin);
        session.Insert(invite);
        token.Consume();

        return new SetupCompleted(admin.Id, invite.Id);
    }
}
