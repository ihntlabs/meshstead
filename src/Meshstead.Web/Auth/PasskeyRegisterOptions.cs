using Marten;
using Meshstead.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record BeginPasskeyRegistration(string InviteCode);

public static class PasskeyRegisterOptionsEndpoint
{
    /// <summary>
    /// The invite the code names, if it can still be used; otherwise the 403 <see cref="Invites.InvalidInvite"/>, before any
    /// ceremony. The route is anonymous: the invite code, not a caller, says who is registering.
    /// </summary>
    public static Task<(ProblemDetails, UsableInvite?)> LoadAsync(BeginPasskeyRegistration cmd, IQuerySession session, TimeProvider clock, CancellationToken ct) =>
        Invites.GateAsync(session, cmd.InviteCode, clock.GetUtcNow(), ct);

    public static async Task<ProblemDetails> ValidateAsync([NotBody] UsableInvite invite, IQuerySession session, CancellationToken ct)
    {
        if (!invite.Invite.IsRecovery)
        {
            var gate = await LocalAuthGate.CheckAsync(session, invite.Person.OrgId, ct);
            if (!ReferenceEquals(gate, WolverineContinue.NoProblems))
                return gate;
        }

        var totp = await session.LoadAsync<UserTotp>(invite.Person.Id, ct);
        if (totp is { Enabled: true })
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.InviteRequiresTotpPasswordResetTitle);

        return WolverineContinue.NoProblems;
    }

    /// <summary>The WebAuthn creation options for the invited person, as Identity writes them.</summary>
    // Idiom deviation: the answer is the JSON text ASP.NET Identity builds for the WebAuthn ceremony, not a resource of ours, so it
    // is written as it comes (TypedResults.Content; skill wolverine-http-return-types, decision table, last row: raw non-resource
    // content). A string would answer text/plain, and parsing it to serialize it again would rewrite Identity's bytes.
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/register/options")]
    public static async Task<ContentHttpResult> Post(BeginPasskeyRegistration cmd, [NotBody] UsableInvite invite, SignInManager<MeshsteadUser> signIn)
    {
        var json = await signIn.MakePasskeyCreationOptionsAsync(new PasskeyUserEntity
        {
            Id = invite.Person.Id.ToString(),
            Name = invite.Person.DisplayName,
            DisplayName = invite.Person.DisplayName,
        });
        return TypedResults.Content(json, "application/json");
    }
}
