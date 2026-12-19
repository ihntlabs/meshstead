using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Tools.Vetting;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

/// <summary>JSON body for <c>POST /api/skills/shared/vet</c>.</summary>
public sealed record VetSharedSkillRequest(
    string? Markdown,
    IReadOnlyList<SkillFile>? Files = null,
    bool? DryRun = null);

public static class VetSharedSkillEndpoint
{
    /// <summary>
    /// Admin-only gate and parse for pre-import shared library skill vetting (JSON or multipart <c>.md</c>/<c>.zip</c>).
    /// Admin authority is checked before any payload validation error is returned.
    /// </summary>
    public static async Task<(ProblemDetails, LoadedSkillVet?)> LoadAsync(
        [NotBody] Person caller,
        HttpRequest request,
        IQuerySession session,
        CancellationToken ct)
    {
        var (gate, _) = await SkillStore.ImportTargetAsync(session, default, "library", null, caller, ct);
        if (gate != SkillGate.Allowed)
            return (gate.Problem(), null);

        bool? queryDryRun = null;
        if (request.Query.TryGetValue("dryRun", out var rawQueryDryRun) && !string.IsNullOrWhiteSpace(rawQueryDryRun.FirstOrDefault()))
        {
            if (!bool.TryParse(rawQueryDryRun.FirstOrDefault(), out var parsedQuery))
                return (Refusals.BadRequest("dryRun must be 'true' or 'false'."), null);
            queryDryRun = parsedQuery;
        }

        var (bodyDryRun, packResult, parseError) = await ReadRequestAsync(request, ct);
        if (parseError is not null)
            return (Refusals.BadRequest(parseError), null);

        if (!packResult!.Ok)
            return (Refusals.BadRequest(packResult.Error!), null);

        var dryRun = queryDryRun ?? bodyDryRun ?? false;
        return (WolverineContinue.NoProblems, new LoadedSkillVet(packResult.Value!, dryRun));
    }

    [NonTransactional]
    [WolverinePost("/api/skills/shared/vet")]
    public static async Task<SkillVettingView> Post(
        [NotBody] LoadedSkillVet loaded,
        IExtensionVettingRunner runner,
        CancellationToken ct)
    {
        var report = await runner.VetSkillAsync(loaded.Pack, loaded.DryRun, ct);
        return SkillVettingView.Of(loaded.Pack, report);
    }

    private static async Task<(bool? DryRun, SkillPackResult<SkillPack>? Pack, string? ParseError)>
        ReadRequestAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.HasFormContentType)
        {
            var (form, formErr) = await SkillPackUpload.ReadFormAsync(request, ct);
            if (form is null) return (null, null, formErr);

            bool? formDryRun = null;
            var dryRunRaw = form["dryRun"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(dryRunRaw))
            {
                if (!bool.TryParse(dryRunRaw, out var parsedForm))
                    return (null, null, "dryRun must be 'true' or 'false'.");
                formDryRun = parsedForm;
            }

            var (pack, fileErr) = await SkillPackUpload.ReadFormPackAsync(form, ct);
            return (formDryRun, pack, fileErr);
        }

        if (!request.HasJsonContentType())
            return (null, null, "Content-Type must be application/json or multipart/form-data.");

        var (json, jsonErr) = await SkillPackUpload.ReadJsonAsync<VetSharedSkillRequest>(request, ct);
        if (json is null) return (null, null, jsonErr);

        var (packRes, packErr) = SkillPackUpload.BuildJsonPack(json.Markdown, json.Files);
        return (json.DryRun, packRes, packErr);
    }
}
