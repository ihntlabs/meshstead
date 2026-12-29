using Meshstead.Identity;
using Microsoft.AspNetCore.Identity;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Lifecycle;

/// <summary>Idempotently deletes an erased person's ASP.NET Identity user row (and cascaded passkeys/logins/claims/tokens).</summary>
[MessageIdentity("meshstead.person.erase-identity.v1")]
public sealed record EraseIdentityUser(Guid PersonId);

public static class EraseIdentityUserHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<Exception>().ScheduleRetry(WorkspaceRemoval.Retries);

    public static void OnException(Exception e, EraseIdentityUser m, Envelope envelope, ILogger<EraseIdentityUser> log)
    {
        log.LogWarning(
            "Erasing Identity user for person {PersonId} failed on attempt {Attempt}: {ExceptionType}",
            m.PersonId,
            envelope.Attempts,
            e.GetType().FullName);
        throw new PersonEraseFailedException(m.PersonId);
    }

    public static async Task HandleAsync(EraseIdentityUser m, UserManager<MeshsteadUser> users)
    {
        var user = await users.FindByIdAsync(m.PersonId.ToString());
        if (user is null)
            return;

        var res = await users.DeleteAsync(user);
        if (!res.Succeeded && await users.FindByIdAsync(m.PersonId.ToString()) is not null)
            throw new PersonEraseFailedException(m.PersonId);
    }
}
