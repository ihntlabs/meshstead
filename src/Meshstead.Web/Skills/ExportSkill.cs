using System.Text;
using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class ExportSkillEndpoint
{
    /// <summary>
    /// Loads the skill pack via <see cref="SkillStore.ExportForViewerAsync"/> (404 when not visible or missing),
    /// then validates the requested <paramref name="format"/> (<c>md</c> or <c>zip</c>).
    /// </summary>
    // Idiom deviation: Skill and SkillVersion are read only through SkillStore (ReadPathTests).
    public static async Task<(ProblemDetails, SkillPack?)> LoadAsync(
        Guid skillId,
        string? format,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (await SkillStore.ExportForViewerAsync(session, skillId, caller, ct) is not { } pack)
            return (Refusals.NotFound(), null);

        if (!string.IsNullOrEmpty(format)
            && !string.Equals(format, "md", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(format, "zip", StringComparison.OrdinalIgnoreCase))
        {
            return (Refusals.BadRequest("format must be 'md' or 'zip'."), null);
        }

        return (WolverineContinue.NoProblems, pack);
    }

    /// <summary>Exports a visible skill as <c>SKILL.md</c> (<c>?format=md</c>, default) or a <c>.zip</c> skill pack (<c>?format=zip</c>).</summary>
    [NonTransactional]
    [WolverineGet("/api/skills/{skillId}/export")]
    public static IResult Get(string? format, [NotBody] SkillPack pack)
    {
        if (string.Equals(format, "zip", StringComparison.OrdinalIgnoreCase))
        {
            var zipBytes = SkillPackCodec.SerializeZip(pack.Name, pack.Description, pack.Body, pack.Files);
            return Results.File(zipBytes, "application/zip", $"{pack.Name}.zip");
        }

        var markdown = SkillPackCodec.SerializeMarkdown(pack.Name, pack.Description, pack.Body);
        return Results.File(Encoding.UTF8.GetBytes(markdown), "text/markdown; charset=utf-8", $"{pack.Name}.md");
    }
}
