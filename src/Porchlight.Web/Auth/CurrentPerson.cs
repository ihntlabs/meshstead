using System.Security.Claims;
using Marten;
using Porchlight.Circles;

namespace Porchlight.Web.Auth;

public static class CurrentPerson
{
    /// <summary>Loads the caller's Person. Authorization has already established that it exists.</summary>
    public static async Task<Person> LoadCallerAsync(this IQuerySession session, ClaimsPrincipal user, CancellationToken ct)
    {
        var id = user.GetPersonId() ?? throw new UnauthorizedAccessException("No authenticated person.");
        return await session.LoadAsync<Person>(id.Value, ct)
            ?? throw new UnauthorizedAccessException("Caller is not a person in this circle.");
    }
}
