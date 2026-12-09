using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>JSON body for <c>POST /api/skills/shared/import</c>.</summary>
public sealed record ImportSharedSkillRequest(
    string? Markdown,
    IReadOnlyList<SkillFile>? Files = null,
    bool AllAgents = false,
    IReadOnlyList<string>? SharedAgents = null);

/// <summary>Parsed org-import payload passed from <c>LoadAsync</c> to <c>Validate</c>.</summary>
public sealed record SharedSkillPackInput(SkillPack Pack, bool AllAgents, IReadOnlyList<string> SharedAgents);

public static class ImportSharedSkillEndpoint
{
    /// <summary>
    /// Admin-only gate and reads for importing a skill pack directly into <c>library</c> scope (JSON or multipart <c>.md</c>/<c>.zip</c>).
    /// Admin authority is checked before any payload validation error is returned.
    /// </summary>
    // Idiom deviation: Skill and SkillVersion are read only through SkillStore (ReadPathTests).
    public static async Task<(ProblemDetails, SharedSkillPackInput?, SkillActTarget, SkillActReads)> LoadAsync(
        [NotBody] Person caller,
        HttpRequest request,
        IQuerySession session,
        CancellationToken ct)
    {
        var (gate, target) = await SkillStore.ImportTargetAsync(session, default, "library", null, caller, ct);
        if (gate != SkillGate.Allowed)
            return (gate.Problem(), null, SkillActTarget.None, SkillActReads.None);

        var (allAgents, sharedAgents, packResult, parseError) = await ReadRequestAsync(request, ct);
        if (parseError is not null)
            return (Refusals.BadRequest(parseError), null, SkillActTarget.None, SkillActReads.None);

        if (!packResult!.Ok)
            return (Refusals.BadRequest(packResult.Error!), null, SkillActTarget.None, SkillActReads.None);

        var pack = packResult.Value!;
        var reads = await SkillStore.ImportReadsAsync(session, caller.OrgId, default, SkillReach.Library, pack.Name, ct);
        return (WolverineContinue.NoProblems, new SharedSkillPackInput(pack, allAgents, sharedAgents), target, reads);
    }

    /// <summary>Validates org agents and runs <see cref="SkillStore.Import"/> in <c>library</c> scope.</summary>
    public static (ProblemDetails, SkillChange?) Validate(
        [NotBody] SharedSkillPackInput input,
        [NotBody] SkillActTarget target,
        [NotBody] SkillActReads reads,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var (answer, write) = SkillStore.Import(
            default,
            target,
            reads,
            input.Pack,
            caller,
            clock.GetUtcNow(),
            explicitAssignment: true,
            allAgents: input.AllAgents,
            sharedAgents: input.SharedAgents);
        return (answer.Problem(), write);
    }

    /// <summary>Commits the imported org skill (and version) in the endpoint's single Marten transaction.</summary>
    [WolverinePost("/api/skills/shared/import")]
    public static (SkillImported, SkillChangeOp) Post([NotBody] SkillChange write) =>
        (new SkillImported(write.Head!.Id, write.Head.Name, write.Head.Version, write.Head.Dropped), new SkillChangeOp(write));

    private static async Task<(bool AllAgents, IReadOnlyList<string> SharedAgents, SkillPackResult<SkillPack>? Pack, string? ParseError)>
        ReadRequestAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.HasFormContentType)
        {
            var (form, formErr) = await SkillPackUpload.ReadFormAsync(request, ct);
            if (form is null) return (false, [], null, formErr);

            var allAgentsRaw = form["allAgents"].FirstOrDefault();
            var allAgents = string.Equals(allAgentsRaw, "true", StringComparison.OrdinalIgnoreCase);

            var sharedAgents = new List<string>();
            foreach (var raw in form["sharedAgents"])
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var trimmed = raw.Trim();
                if (trimmed.StartsWith('['))
                {
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<List<string>>(trimmed);
                        if (parsed is not null) sharedAgents.AddRange(parsed);
                    }
                    catch (JsonException)
                    {
                        return (false, [], null, "sharedAgents must be a valid JSON array of agent ids.");
                    }
                }
                else
                {
                    sharedAgents.Add(trimmed);
                }
            }

            var (pack, fileErr) = await SkillPackUpload.ReadFormPackAsync(form, ct);
            return (allAgents, sharedAgents, pack, fileErr);
        }

        if (!request.HasJsonContentType())
            return (false, [], null, "Content-Type must be application/json or multipart/form-data.");

        var (json, jsonErr) = await SkillPackUpload.ReadJsonAsync<ImportSharedSkillRequest>(request, ct);
        if (json is null) return (false, [], null, jsonErr);

        var (packRes, packErr) = SkillPackUpload.BuildJsonPack(json.Markdown, json.Files);
        return (json.AllAgents, json.SharedAgents ?? [], packRes, packErr);
    }
}
