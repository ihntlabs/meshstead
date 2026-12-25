using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Tools.Vetting;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Skills;

/// <summary>JSON body for <c>POST /api/agents/{agentId}/skills/vet</c>.</summary>
public sealed record VetSkillRequest(
    string? Markdown,
    IReadOnlyList<SkillFile>? Files = null,
    string? Scope = null,
    Guid? RoomId = null,
    bool? DryRun = null);

public sealed record LoadedSkillVet(SkillPack Pack, bool DryRun);

public static class VetSkillEndpoint
{
    /// <summary>
    /// Gate and parse for pre-import skill vetting (JSON or multipart <c>.md</c>/<c>.zip</c>).
    /// Agent and scope/room authority are checked before any payload validation error is returned.
    /// </summary>
    public static async Task<(ProblemDetails, LoadedSkillVet?)> LoadAsync(
        [Entity("agentId", Required = false)] AgentDefinition? agent,
        [NotBody] Person caller,
        HttpRequest request,
        IQuerySession session,
        CancellationToken ct)
    {
        if (agent is null || agent.OrgId != caller.OrgId || (agent.OwnerPersonId is { } owner && owner != caller.Id))
            return (Refusals.NotFound(), null);

        bool? queryDryRun = null;
        if (request.Query.TryGetValue("dryRun", out var rawQueryDryRun) && !string.IsNullOrWhiteSpace(rawQueryDryRun.FirstOrDefault()))
        {
            if (bool.TryParse(rawQueryDryRun.FirstOrDefault(), out var parsedQuery))
                queryDryRun = parsedQuery;
            else
                queryDryRun = null;
        }

        var (scope, roomId, bodyDryRun, packResult, parseError) = await ReadRequestAsync(request, ct);

        if (parseError == "roomId must be a valid GUID.")
            return (Refusals.BadRequest(parseError), null);

        if (string.Equals(scope, "room", StringComparison.OrdinalIgnoreCase) && roomId is null)
            return (Refusals.BadRequest("roomId is required when scope is 'room'."), null);

        var agentId = new AgentId(agent.Id);
        var (gate, _) = await SkillStore.ImportTargetAsync(session, agentId, scope, roomId, caller, ct);
        if (gate != SkillGate.Allowed)
            return (gate.Problem(), null);

        if (request.Query.TryGetValue("dryRun", out var qCheck)
            && !string.IsNullOrWhiteSpace(qCheck.FirstOrDefault())
            && !bool.TryParse(qCheck.FirstOrDefault(), out _))
        {
            return (Refusals.BadRequest("dryRun must be 'true' or 'false'."), null);
        }

        if (parseError is not null)
            return (Refusals.BadRequest(parseError), null);

        if (!string.IsNullOrEmpty(scope)
            && !string.Equals(scope, "library", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(scope, "room", StringComparison.OrdinalIgnoreCase))
        {
            return (Refusals.BadRequest("scope must be 'library' or 'room'."), null);
        }

        if (!packResult!.Ok)
            return (Refusals.BadRequest(packResult.Error!), null);

        var dryRun = queryDryRun ?? bodyDryRun ?? false;
        return (WolverineContinue.NoProblems, new LoadedSkillVet(packResult.Value!, dryRun));
    }

    [NonTransactional]
    [WolverinePost("/api/agents/{agentId}/skills/vet")]
    public static async Task<SkillVettingView> Post(
        [NotBody] LoadedSkillVet loaded,
        IExtensionVettingRunner runner,
        CancellationToken ct)
    {
        var report = await runner.VetSkillAsync(loaded.Pack, loaded.DryRun, ct);
        return SkillVettingView.Of(loaded.Pack, report);
    }

    private static async Task<(string? Scope, Guid? RoomId, bool? DryRun, SkillPackResult<SkillPack>? Pack, string? ParseError)>
        ReadRequestAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.HasFormContentType)
        {
            var (form, formErr) = await SkillPackUpload.ReadFormAsync(request, ct);
            if (form is null) return (null, null, null, null, formErr);

            var scope = form["scope"].FirstOrDefault();
            Guid? roomId = null;
            var roomRaw = form["roomId"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(roomRaw))
            {
                if (!Guid.TryParse(roomRaw, out var parsedRoom))
                    return (scope, null, null, null, "roomId must be a valid GUID.");
                roomId = parsedRoom;
            }

            bool? formDryRun = null;
            var dryRunRaw = form["dryRun"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(dryRunRaw))
            {
                if (!bool.TryParse(dryRunRaw, out var parsedForm))
                    return (scope, roomId, null, null, "dryRun must be 'true' or 'false'.");
                formDryRun = parsedForm;
            }

            var (pack, fileErr) = await SkillPackUpload.ReadFormPackAsync(form, ct);
            return (scope, roomId, formDryRun, pack, fileErr);
        }

        if (!request.HasJsonContentType())
            return (null, null, null, null, "Content-Type must be application/json or multipart/form-data.");

        var (json, jsonErr) = await SkillPackUpload.ReadJsonAsync<VetSkillRequest>(request, ct);
        if (json is null) return (null, null, null, null, jsonErr);

        var (packRes, packErr) = SkillPackUpload.BuildJsonPack(json.Markdown, json.Files);
        return (json.Scope, json.RoomId, json.DryRun, packRes, packErr);
    }
}
