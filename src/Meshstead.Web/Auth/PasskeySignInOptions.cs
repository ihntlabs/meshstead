using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public static class PasskeySignInOptionsEndpoint
{
    public static Task<ProblemDetails> ValidateAsync(IQuerySession session, CancellationToken ct) =>
        LocalAuthGate.CheckAsync(session, orgId: null, ct);

    /// <summary>The WebAuthn request options for a sign-in, as Identity writes them. Anonymous: nobody is signed in yet.</summary>
    // Idiom deviation: the answer is the JSON text ASP.NET Identity builds for the WebAuthn ceremony, not a resource of ours, so it
    // is written as it comes (TypedResults.Content; skill wolverine-http-return-types, decision table, last row: raw non-resource
    // content). A string would answer text/plain, and parsing it to serialize it again would rewrite Identity's bytes.
    [AllowAnonymous]
    [WolverinePost("/api/auth/passkey/signin/options")]
    public static async Task<ContentHttpResult> Post(SignInManager<MeshsteadUser> signIn) =>
        TypedResults.Content(await signIn.MakePasskeyRequestOptionsAsync(null), "application/json");
}
