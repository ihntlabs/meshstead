using Meshstead.Skills;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>
/// How the skill acts answer on the wire. The gate and the decisions are Core's; this is only their status codes, as the
/// <see cref="ProblemDetails"/> a <c>LoadAsync</c> or <c>Validate</c> hands Wolverine first (skill wolverine-http-return-types, decision
/// table row 1): <see cref="WolverineContinue.NoProblems"/>, by reference, to go on, else a new refusal from <see cref="Refusals"/>. A
/// skill the caller may not see is the fixed 404 body and one they may see and not act on the fixed 403 body: the same bytes for every
/// request with that status, so they tell the caller nothing an empty body did not (owner's default 1). A conflict is a 409 whose title
/// is the sentence (a <see cref="SkillCopy"/> constant), the same bytes as before. Only the named good verdict goes on; a verdict
/// nobody named refuses (skill wolverine-handlers-railway-programming, "Excluding the bad states instead of requiring the good one").
/// </summary>
internal static class SkillActAnswers
{
    /// <summary>What a loader hands Wolverine for a gate: a continue when allowed, a 403 when forbidden, and a 404 for anything else.</summary>
    public static ProblemDetails Problem(this SkillGate gate) => gate switch
    {
        SkillGate.Allowed => WolverineContinue.NoProblems,
        SkillGate.Forbidden => Refusals.Forbidden(),
        _ => Refusals.NotFound(),
    };

    /// <summary>
    /// What a <c>Validate</c> hands Wolverine for a decision: a continue when it goes on, the 409 with its sentence for a conflict, and a
    /// 404 for anything else (nothing to act on).
    /// </summary>
    public static ProblemDetails Problem(this SkillActAnswer answer) => answer.Result switch
    {
        SkillActResult.Done => WolverineContinue.NoProblems,
        SkillActResult.Forbidden => Refusals.Forbidden(),
        // SkillActAnswer.Conflict always carries its sentence (were it null, the writer would fill in "Conflict", as Results.Problem did).
        SkillActResult.Conflict => Refusals.Conflict(answer.Title!),
        SkillActResult.Invalid => Refusals.BadRequest(answer.Title!),
        _ => Refusals.NotFound(),
    };
}
