using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Setup;

public sealed record SetupOrg(string Token, string OrgName, string AdminDisplayName, string? TimeZone = null, string? Email = null);

public sealed record SetupCompleted(Guid PersonId, string InviteCode) : CreationResponse("/api/people/" + PersonId);

public static class SetupEndpoint
{
    public const string AlreadyDoneTitle = "Setup has already been completed.";
    public const string BadTokenTitle = "The setup token is not valid.";
    public const string NamesTitle = "Your organization's name and your own are required (up to 100 characters each).";

    /// <summary>
    /// First-run setup stays closed once done: an org already there is a 409 before the token is even looked at. Then the setup token
    /// (a timing-safe compare, <see cref="SetupToken.Matches"/>) and the two names. The route is anonymous: the token, not a caller,
    /// says who may set up.
    /// </summary>
    public static async Task<ProblemDetails> ValidateAsync(SetupOrg cmd, IQuerySession session, SetupToken token, CancellationToken ct)
    {
        if (await session.Query<Organization>().AnyAsync(ct))
            return Refusals.Conflict(AlreadyDoneTitle);
        if (!token.Matches(cmd.Token))
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = BadTokenTitle };
        if (Names.Invalid(cmd.OrgName) || Names.Invalid(cmd.AdminDisplayName))
            return Refusals.BadRequest(NamesTitle);
        if (!string.IsNullOrWhiteSpace(cmd.Email) && !Person.IsValidEmail(cmd.Email))
            return Refusals.BadRequest("Please enter a valid email address.");
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// The org, its first admin and the admin's invite, inserted in the endpoint's one commit (skill
    /// wolverine-handlers-declarative-persistence, "Combining storage actions with other return types") beside the
    /// <see cref="SetupLock"/>, whose single id lets only one of two simultaneous setups commit. 201 with the admin's invite.
    /// </summary>
    [AllowAnonymous]
    [WolverinePost("/api/setup")]
    public static (SetupCompleted, Insert<SetupLock>, Insert<Organization>, Insert<Person>, Insert<Invite>) Post(
        SetupOrg cmd, SetupToken token, TimeProvider clock, IPluginCatalog? plugins = null)
    {
        var org = new Organization
        {
            Id = Guid.NewGuid(),
            Name = cmd.OrgName.Trim(),
            PluginsOptInVersion = 1,
            EnabledPlugins = [.. (plugins?.All ?? []).Where(p => p.DefaultEnabled).Select(p => p.Id)],
        };
        var admin = new Person
        {
            Id = Guid.NewGuid(),
            OrgId = org.Id,
            DisplayName = cmd.AdminDisplayName.Trim(),
            Role = OrgRole.Admin,
            CreatedAt = clock.GetUtcNow(),
        };
        if (Person.IsValidTimeZone(cmd.TimeZone))
            admin.TimeZone = cmd.TimeZone!;
        if (!string.IsNullOrWhiteSpace(cmd.Email))
            admin.Email = cmd.Email.Trim();
        var (invite, inviteCode) = Invite.Issue(admin.Id, clock.GetUtcNow());
        token.Consume();

        return (new SetupCompleted(admin.Id, inviteCode), Storage.Insert(new SetupLock()), Storage.Insert(org), Storage.Insert(admin), Storage.Insert(invite));
    }
}
