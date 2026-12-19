using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Extensions;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Tools.Vetting;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// Secret-free JSON body for <c>POST /api/admin/extension-packs/vet</c>.
/// Intentionally accepts ZERO secret values.
/// </summary>
public sealed record ExtensionPackVetRequest(
    string? CatalogSlug = null,
    string? ManifestJson = null,
    bool? DryRun = null);

public sealed record LoadedExtensionPackVet(
    ParsedExtensionPack Pack,
    bool DryRun,
    IReadOnlyList<CapabilityFinding> ExtraFindings);

public static class VetExtensionPackEndpoint
{
    private static readonly JsonSerializerOptions JsonDefaults = new(JsonSerializerDefaults.Web);

    public static async Task<(ProblemDetails, LoadedExtensionPackVet?)> LoadAsync(
        [NotBody] Person caller,
        HttpRequest request,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        bool? queryDryRun = null;
        if (request.Query.TryGetValue("dryRun", out var rawQueryDryRun) && !string.IsNullOrWhiteSpace(rawQueryDryRun.FirstOrDefault()))
        {
            if (!bool.TryParse(rawQueryDryRun.FirstOrDefault(), out var parsedQuery))
                return (Refusals.BadRequest("dryRun must be 'true' or 'false'."), null);
            queryDryRun = parsedQuery;
        }

        var (pack, bodyDryRun, error) = await ReadPackAsync(request, ct);
        if (error is not null || pack is null)
            return (Refusals.BadRequest(error ?? "Invalid extension pack."), null);

        var dryRun = queryDryRun ?? bodyDryRun ?? true;

        var extraFindings = new List<CapabilityFinding>();
        foreach (var srv in pack.McpServers)
        {
            if (srv.Transport != McpTransportKind.Http || string.IsNullOrWhiteSpace(srv.Url))
                continue;
            if (await VetMcpUrlHelper.CheckAsync(caller.OrgId, srv.Slug, srv.Url, destinations, resolver, floor, ct) is { } finding)
                extraFindings.Add(finding);
        }

        return (WolverineContinue.NoProblems, new LoadedExtensionPackVet(pack, dryRun, extraFindings));
    }

    [Authorize(Policy = Policies.Admin)]
    [NonTransactional]
    [WolverinePost("/api/admin/extension-packs/vet")]
    public static async Task<VettingReportView> Post(
        [NotBody] LoadedExtensionPackVet loaded,
        IExtensionVettingRunner runner,
        CancellationToken ct)
    {
        var report = await runner.VetPackAsync(loaded.Pack, loaded.DryRun, ct);
        return VettingReportView.Of(report, loaded.ExtraFindings);
    }

    private static async Task<(ParsedExtensionPack? Pack, bool? DryRun, string? Error)> ReadPackAsync(
        HttpRequest request,
        CancellationToken ct)
    {
        if (request.HasFormContentType)
        {
            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync(ct);
            }
            catch (InvalidDataException)
            {
                return (null, null, "The uploaded form data is invalid or exceeds size limits.");
            }

            bool? formDryRun = null;
            var rawFormDryRun = form["dryRun"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(rawFormDryRun))
            {
                if (!bool.TryParse(rawFormDryRun, out var parsedForm))
                    return (null, null, "dryRun must be 'true' or 'false'.");
                formDryRun = parsedForm;
            }

            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
                return (null, formDryRun, "Upload an extension pack .zip archive.");
            if (file.Length > ExtensionPackRules.MaxZipBytes)
                return (null, formDryRun, $"Extension pack archive must be at most {ExtensionPackRules.MaxZipBytes / (1024 * 1024)} MiB.");

            await using var stream = file.OpenReadStream();
            var parsed = ExtensionPackCodec.ParseZip(stream);
            return parsed.Ok
                ? (parsed.Pack, formDryRun, null)
                : (null, formDryRun, parsed.Error);
        }

        if (!request.HasJsonContentType())
            return (null, null, "Content-Type must be application/json or multipart/form-data.");

        ExtensionPackVetRequest? body;
        try
        {
            body = await request.ReadFromJsonAsync<ExtensionPackVetRequest>(JsonDefaults, ct);
        }
        catch (JsonException)
        {
            return (null, null, "Invalid JSON request body.");
        }

        if (body is null)
            return (null, null, "Request body is required.");

        if (!string.IsNullOrWhiteSpace(body.CatalogSlug))
        {
            var curated = ExtensionPackCatalog.Find(body.CatalogSlug);
            return curated is null
                ? (null, body.DryRun, $"Unknown catalog extension pack \"{body.CatalogSlug}\".")
                : (curated, body.DryRun, null);
        }

        var manifestResult = ExtensionPackCodec.ParseManifestJson(body.ManifestJson);
        return manifestResult.Ok
            ? (manifestResult.Pack, body.DryRun, null)
            : (null, body.DryRun, manifestResult.Error);
    }
}
