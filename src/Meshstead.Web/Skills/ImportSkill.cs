using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Skills;

/// <summary>JSON body for <c>POST /api/agents/{agentId}/skills/import</c>.</summary>
public sealed record ImportSkillRequest(
    string? Markdown,
    IReadOnlyList<SkillFile>? Files = null,
    string? Scope = null,
    Guid? RoomId = null);

/// <summary>Response for a successful skill import.</summary>
public sealed record SkillImported(Guid SkillId, string Name, int Version, IReadOnlyList<string> Dropped);

/// <summary>Parsed import payload passed from <c>LoadAsync</c> to <c>Validate</c>.</summary>
public sealed record SkillPackInput(AgentId AgentId, SkillPack Pack, string? Scope);

public static class ImportSkillEndpoint
{
    private const int MaxUploadBytes = SkillPackCodec.MaxMarkdownBytes + SkillLimits.MaxFilesBytes + 64 * 1024;

    /// <summary>
    /// Gate and reads for importing a skill pack (JSON or multipart <c>.md</c>/<c>.zip</c>).
    /// Agent and scope/room authority are checked before any payload validation error is returned.
    /// </summary>
    // Idiom deviation: Skill and SkillVersion are read only through SkillStore (ReadPathTests).
    public static async Task<(ProblemDetails, SkillPackInput?, SkillActTarget, SkillActReads)> LoadAsync(
        [Entity("agentId", Required = false)] AgentDefinition? agent,
        [NotBody] Person caller,
        HttpRequest request,
        IQuerySession session,
        CancellationToken ct)
    {
        if (agent is null || agent.OrgId != caller.OrgId || (agent.OwnerPersonId is { } owner && owner != caller.Id))
            return (Refusals.NotFound(), null, SkillActTarget.None, SkillActReads.None);

        var (scope, roomId, packResult, parseError) = await ReadRequestAsync(request, ct);

        if (parseError == "roomId must be a valid GUID.")
            return (Refusals.BadRequest(parseError), null, SkillActTarget.None, SkillActReads.None);

        if (string.Equals(scope, "room", StringComparison.OrdinalIgnoreCase) && roomId is null)
            return (Refusals.BadRequest("roomId is required when scope is 'room'."), null, SkillActTarget.None, SkillActReads.None);

        var agentId = new AgentId(agent.Id);
        var (gate, target) = await SkillStore.ImportTargetAsync(session, agentId, scope, roomId, caller, ct);
        if (gate != SkillGate.Allowed)
            return (gate.Problem(), null, SkillActTarget.None, SkillActReads.None);

        if (parseError is not null)
            return (Refusals.BadRequest(parseError), null, SkillActTarget.None, SkillActReads.None);

        if (!packResult!.Ok)
            return (Refusals.BadRequest(packResult.Error!), null, SkillActTarget.None, SkillActReads.None);

        var pack = packResult.Value!;
        var reach = target.Room is { } room ? SkillReach.InRoom(new RoomId(room.Id)) : SkillReach.Library;
        var reads = await SkillStore.ImportReadsAsync(session, caller.OrgId, agentId, reach, pack.Name, ct);
        return (WolverineContinue.NoProblems, new SkillPackInput(agentId, pack, scope), target, reads);
    }

    /// <summary>Validates scope and runs <see cref="SkillStore.Import"/>.</summary>
    public static (ProblemDetails, SkillChange?) Validate(
        [NotBody] SkillPackInput input,
        [NotBody] SkillActTarget target,
        [NotBody] SkillActReads reads,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        if (!string.IsNullOrEmpty(input.Scope)
            && !string.Equals(input.Scope, "library", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(input.Scope, "room", StringComparison.OrdinalIgnoreCase))
        {
            return (Refusals.BadRequest("scope must be 'library' or 'room'."), null);
        }

        var (answer, write) = SkillStore.Import(input.AgentId, target, reads, input.Pack, caller, clock.GetUtcNow(), explicitAssignment: false);
        return (answer.Problem(), write);
    }

    /// <summary>Commits the imported skill (and version) in the endpoint's single Marten transaction.</summary>
    [WolverinePost("/api/agents/{agentId}/skills/import")]
    public static (SkillImported, SkillChangeOp) Post([NotBody] SkillChange write) =>
        (new SkillImported(write.Head!.Id, write.Head.Name, write.Head.Version, write.Head.Dropped), new SkillChangeOp(write));

    private static async Task<(string? Scope, Guid? RoomId, SkillPackResult<SkillPack>? Pack, string? ParseError)> ReadRequestAsync(
        HttpRequest request,
        CancellationToken ct)
    {
        if (request.HasFormContentType)
        {
            var (form, formErr) = await SkillPackUpload.ReadFormAsync(request, ct);
            if (form is null) return (null, null, null, formErr);

            var scope = form["scope"].FirstOrDefault();
            Guid? roomId = null;
            var roomRaw = form["roomId"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(roomRaw))
            {
                if (!Guid.TryParse(roomRaw, out var parsedRoom))
                    return (scope, null, null, "roomId must be a valid GUID.");
                roomId = parsedRoom;
            }

            var (pack, fileErr) = await SkillPackUpload.ReadFormPackAsync(form, ct);
            return (scope, roomId, pack, fileErr);
        }

        if (!request.HasJsonContentType())
            return (null, null, null, "Content-Type must be application/json or multipart/form-data.");

        var (json, jsonErr) = await SkillPackUpload.ReadJsonAsync<ImportSkillRequest>(request, ct);
        if (json is null) return (null, null, null, jsonErr);

        var (packRes, packErr) = SkillPackUpload.BuildJsonPack(json.Markdown, json.Files);
        return (json.Scope, json.RoomId, packRes, packErr);
    }
}

internal static class SkillPackUpload
{
    public const int MaxUploadBytes = SkillPackCodec.MaxMarkdownBytes + SkillLimits.MaxFilesBytes + 64 * 1024;

    public static async Task<(IFormCollection? Form, string? Error)> ReadFormAsync(HttpRequest request, CancellationToken ct)
    {
        try
        {
            return (await request.ReadFormAsync(ct), null);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return (null, "Invalid multipart form data.");
        }
    }

    public static async Task<(SkillPackResult<SkillPack>? Pack, string? Error)> ReadFormPackAsync(IFormCollection form, CancellationToken ct)
    {
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null || file.Length == 0)
            return (null, "A .md or .zip skill file is required.");

        if (file.Length > MaxUploadBytes)
            return (null, SkillCopy.FilesTooLarge);

        await using var stream = file.OpenReadStream();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        ms.Position = 0;

        var isZip = IsZipUpload(file.FileName, ms);
        ms.Position = 0;
        var pack = isZip
            ? SkillPackCodec.ParseZip(ms)
            : SkillPackCodec.ParseMarkdown(ms.ToArray());

        return (pack, null);
    }

    public static async Task<(T? Body, string? Error)> ReadJsonAsync<T>(HttpRequest request, CancellationToken ct) where T : class
    {
        try
        {
            var body = await request.ReadFromJsonAsync<T>(ct);
            return body is null ? (null, "Request body is required.") : (body, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            return (null, "Invalid JSON request body.");
        }
    }

    public static (SkillPackResult<SkillPack>? Pack, string? Error) BuildJsonPack(string? markdown, IReadOnlyList<SkillFile>? files)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return (null, "markdown is required.");

        var mdResult = SkillPackCodec.ParseMarkdown(markdown);
        if (!mdResult.Ok)
            return (mdResult, null);

        var filesResult = SkillPackCodec.ValidateFiles(files);
        if (!filesResult.Ok)
            return (SkillPackResult<SkillPack>.Fail(filesResult.Error!), null);

        return (SkillPackResult<SkillPack>.Success(mdResult.Value! with { Files = filesResult.Value! }), null);
    }

    private static bool IsZipUpload(string? fileName, Stream stream)
    {
        if (!string.IsNullOrEmpty(fileName) && fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return true;

        Span<byte> magic = stackalloc byte[4];
        var read = stream.Read(magic);
        return read >= 2 && magic[0] == (byte)'P' && magic[1] == (byte)'K';
    }
}
