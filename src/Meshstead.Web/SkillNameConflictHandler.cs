using Meshstead.Skills;
using Microsoft.AspNetCore.Diagnostics;

namespace Meshstead.Web;

/// <summary>
/// Turns one failure into a 409: a unique violation on the skills' live-key index (<see cref="SkillStore.LiveKeyIndex"/>), which is how
/// two writers racing to give a skill the same name end (two first Shares of a name; an Undo bringing back a skill while another write
/// takes its name). Wolverine's mapping of lost version checks to 409 cannot see it: it is not a <c>ConcurrencyException</c>. Every other
/// exception, a unique violation on any other index included, is declined (false), so it goes on as it did before this handler existed
/// (Ruling 30). The skill acts stay pure: no catch, no explicit commit.
/// </summary>
public sealed class SkillNameConflictHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (!StoreRaces.IsUniqueViolationOn(exception, SkillStore.LiveKeyIndex)) return false;

        await Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SkillCopy.NameTakenNow).ExecuteAsync(httpContext);
        return true;
    }
}
