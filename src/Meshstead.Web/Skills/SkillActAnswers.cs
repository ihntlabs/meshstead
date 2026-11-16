using Meshstead.Skills;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>
/// How the skill acts answer on the wire. The gate and the decisions are Core's; this is only their status codes. A refusal is an
/// empty body: a skill the caller may not see is a 404, one they may see and not act on a 403, and a conflict is a 409 whose title
/// is the sentence (a <see cref="SkillCopy"/> constant).
/// </summary>
internal static class SkillActAnswers
{
    /// <summary>What a loader hands Wolverine for a gate: a continue when allowed, else the empty 403 or 404.</summary>
    public static IResult Answer(this SkillGate gate) => gate switch
    {
        SkillGate.Allowed => WolverineContinue.Result(),
        SkillGate.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
        _ => Results.NotFound(),
    };

    /// <summary>What a <c>Validate</c> hands Wolverine for a decision: a continue when it goes on, else the empty 404 or the 409.</summary>
    public static IResult Answer(this SkillActAnswer answer) => answer.Result switch
    {
        SkillActResult.Done => WolverineContinue.Result(),
        SkillActResult.NotFound => Results.NotFound(),
        _ => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: answer.Title),
    };
}
