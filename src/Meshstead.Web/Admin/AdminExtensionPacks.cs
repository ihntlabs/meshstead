using System.Text.Json;
using Marten;
using Meshstead.Connections;
using Meshstead.Extensions;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Tools.Extensions;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Meshstead.Web.Skills;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record ExtensionCapabilitiesView(
    bool HasStdioCommands,
    bool HasSkillScripts,
    IReadOnlyList<string> NetworkHosts,
    IReadOnlyList<string> RequiredSecretKeys,
    IReadOnlyList<string> ScriptPaths,
    DisclosureRiskLevel RiskLevel = DisclosureRiskLevel.Low,
    bool HasHiddenUnicode = false)
{
    public static ExtensionCapabilitiesView Of(ExtensionCapabilities c) =>
        new(
            c.HasStdioCommands,
            c.HasSkillScripts,
            c.NetworkHosts,
            c.RequiredSecretKeys,
            c.ScriptPaths,
            c.RiskLevel,
            c.HasHiddenUnicode);
}

public sealed record ExtensionPackServerSummary(
    string Slug,
    string Name,
    string Transport,
    string? Url,
    string? Command,
    IReadOnlyList<string> Args,
    string AuthKind,
    string? AuthHeaderName,
    IReadOnlyList<string> SecretEnvKeys,
    bool RequiresAuthSecret,
    IReadOnlyList<McpEnvEntryView> PlainEnv,
    bool AlreadyExists);

public sealed record ExtensionPackSkillSummary(
    string Name,
    string Description,
    int FileCount,
    bool HasScripts,
    IReadOnlyList<string> ScriptPaths,
    IReadOnlyList<string> Dropped,
    bool AlreadyExists);

public sealed record ExtensionPackView(
    string Slug,
    string Name,
    string Version,
    string Description,
    string? Author,
    string? Homepage,
    string Category,
    string SourceKind,
    bool Enabled,
    IReadOnlyList<string> McpServerSlugs,
    int ToolCount,
    int McpAppCount,
    IReadOnlyList<Guid> SkillIds,
    IReadOnlyList<string> SkillNames,
    ExtensionCapabilitiesView Capabilities,
    DateTimeOffset InstalledAt,
    DateTimeOffset UpdatedAt)
{
    public static ExtensionPackView Of(ExtensionPack p, IReadOnlyDictionary<string, McpServer> serversBySlug)
    {
        var toolCount = 0;
        var mcpAppCount = 0;
        foreach (var slug in p.McpServerSlugs ?? [])
        {
            if (!serversBySlug.TryGetValue(slug, out var srv)) continue;
            var tools = srv.Tools ?? [];
            toolCount += tools.Count;
            mcpAppCount += tools.Count(t => !string.IsNullOrWhiteSpace(t.UiResourceUri));
        }

        return new(
            p.Slug,
            p.Name,
            p.PackVersion,
            p.Description,
            p.Author,
            p.Homepage,
            p.Category,
            p.SourceKind,
            p.Enabled,
            p.McpServerSlugs ?? [],
            toolCount,
            mcpAppCount,
            p.SkillIds ?? [],
            p.SkillNames ?? [],
            ExtensionCapabilitiesView.Of(p.Capabilities ?? new ExtensionCapabilities()),
            p.InstalledAt,
            p.UpdatedAt);
    }
}

public sealed record ExtensionPackCatalogItemView(
    string Slug,
    string Name,
    string Version,
    string Description,
    string? Author,
    string? Homepage,
    string Category,
    bool Installed,
    IReadOnlyList<ExtensionPackServerSummary> McpServers,
    IReadOnlyList<ExtensionPackSkillSummary> Skills,
    ExtensionCapabilitiesView Capabilities,
    IReadOnlyList<string> Warnings);

public sealed record ExtensionPackPreviewView(
    string Slug,
    string Name,
    string Version,
    string Description,
    string? Author,
    string? Homepage,
    string Category,
    string SourceKind,
    bool PackAlreadyInstalled,
    IReadOnlyList<ExtensionPackServerSummary> McpServers,
    IReadOnlyList<ExtensionPackSkillSummary> Skills,
    ExtensionCapabilitiesView Capabilities,
    IReadOnlyList<string> Warnings,
    CapabilityDisclosureView? Disclosure = null);

public sealed record ExtensionPackPreviewRequest(string? ManifestJson = null, string? CatalogSlug = null);

public sealed record ExtensionPackInstallRequest(
    string? CatalogSlug = null,
    string? ManifestJson = null,
    string? Trust = null,
    bool AllAgents = true,
    IReadOnlyList<string>? SharedAgents = null,
    Dictionary<string, string>? ServerSecrets = null,
    Dictionary<string, Dictionary<string, string>>? ServerEnvSecrets = null,
    Dictionary<string, Dictionary<string, string>>? ServerPlainEnv = null,
    Dictionary<string, string>? ServerOAuthClientIds = null,
    Dictionary<string, string>? ServerOAuthScopes = null);

public sealed record ExtensionPackEnabledInput(bool? Enabled);

internal static class ExtensionPackMapper
{
    public static IReadOnlyList<ExtensionPackServerSummary> SummarizeServers(
        ParsedExtensionPack pack,
        IReadOnlySet<string> existingMcpSlugs) =>
        [
            .. pack.McpServers.Select(s => new ExtensionPackServerSummary(
                InvisibleUnicode.Sanitize(s.Slug),
                InvisibleUnicode.Sanitize(s.Name),
                McpRules.ToWireTransportKind(s.Transport),
                s.Url is null ? null : InvisibleUnicode.Sanitize(s.Url),
                s.Command is null ? null : InvisibleUnicode.Sanitize(s.Command),
                [.. s.Args.Select(InvisibleUnicode.Sanitize)],
                McpRules.ToWireAuthKind(s.AuthKind),
                s.AuthHeaderName is null ? null : InvisibleUnicode.Sanitize(s.AuthHeaderName),
                [.. s.SecretEnvKeys.Select(InvisibleUnicode.Sanitize)],
                s.RequiresAuthSecret,
                [.. s.PlainEnv.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new McpEnvEntryView(InvisibleUnicode.Sanitize(kv.Key), InvisibleUnicode.Sanitize(kv.Value), IsSecret: false))],
                existingMcpSlugs.Contains(s.Slug))),
        ];

    public static IReadOnlyList<ExtensionPackSkillSummary> SummarizeSkills(
        ParsedExtensionPack pack,
        IReadOnlySet<string> existingSkillNames) =>
        [
            .. pack.Skills.Select(sk =>
            {
                var scripts = sk.Files
                    .Where(f => f.Path.StartsWith("scripts/", StringComparison.Ordinal))
                    .Select(f => f.Path)
                    .Order(StringComparer.Ordinal)
                    .ToList();
                return new ExtensionPackSkillSummary(
                    InvisibleUnicode.Sanitize(sk.Name),
                    InvisibleUnicode.Sanitize(sk.Description),
                    sk.Files.Count,
                    scripts.Count > 0,
                    [.. scripts.Select(InvisibleUnicode.Sanitize)],
                    [.. sk.Dropped.Select(InvisibleUnicode.Sanitize)],
                    existingSkillNames.Contains(sk.Name));
            }),
        ];

    public static async Task<(ParsedExtensionPack? Pack, string SourceKind, ExtensionPackInstallRequest? Options, string? Error)>
        ReadPreviewOrInstallAsync(HttpRequest request, CancellationToken ct)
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
                return (null, "zip", null, "The uploaded form data is invalid or exceeds size limits.");
            }

            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
                return (null, "zip", null, "Upload an extension pack .zip archive.");
            if (file.Length > ExtensionPackRules.MaxZipBytes)
                return (null, "zip", null, $"Extension pack archive must be at most {ExtensionPackRules.MaxZipBytes / (1024 * 1024)} MiB.");

            ExtensionPackInstallRequest? options = null;
            var rawOptions = form["options"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(rawOptions))
            {
                try
                {
                    options = JsonSerializer.Deserialize<ExtensionPackInstallRequest>(rawOptions, JsonDefaults);
                }
                catch (JsonException)
                {
                    return (null, "zip", null, "Invalid options JSON.");
                }
            }

            await using var stream = file.OpenReadStream();
            var parsed = ExtensionPackCodec.ParseZip(stream);
            return parsed.Ok
                ? (parsed.ValueOrNull(), "zip", options, null)
                : (null, "zip", options, parsed.Error);
        }

        if (!request.HasJsonContentType())
            return (null, "manifest", null, "Content-Type must be application/json or multipart/form-data.");

        ExtensionPackInstallRequest? body;
        try
        {
            body = await request.ReadFromJsonAsync<ExtensionPackInstallRequest>(JsonDefaults, ct);
        }
        catch (JsonException)
        {
            return (null, "manifest", null, "Invalid JSON request body.");
        }

        if (body is null)
            return (null, "manifest", null, "Request body is required.");

        if (!string.IsNullOrWhiteSpace(body.CatalogSlug))
        {
            var curated = ExtensionPackCatalog.Find(body.CatalogSlug);
            return curated is null
                ? (null, "curated", body, $"Unknown catalog extension pack \"{body.CatalogSlug}\".")
                : (curated, "curated", body, null);
        }

        var manifestResult = ExtensionPackCodec.ParseManifestJson(body.ManifestJson);
        return manifestResult.Ok
            ? (manifestResult.Pack, "manifest", body, null)
            : (null, "manifest", body, manifestResult.Error);
    }

    private static ParsedExtensionPack? ValueOrNull(this ExtensionPackParseResult r) => r.Pack;

    private static readonly JsonSerializerOptions JsonDefaults = new(JsonSerializerDefaults.Web);
}

public static class AdminListExtensionPacksEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/extension-packs")]
    public static async Task<IReadOnlyList<ExtensionPackView>> Get(
        [NotBody] Person caller,
        ExtensionPackStore packStore,
        McpServerStore mcpStore,
        CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var packs = await packStore.ListAsync(org, ct);
        if (packs.Count == 0) return [];
        var servers = (await mcpStore.ListAsync(org, ct)).ToDictionary(s => s.Slug, StringComparer.Ordinal);
        return [.. packs.Select(p => ExtensionPackView.Of(p, servers))];
    }
}

public static class AdminExtensionPackCatalogEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/extension-packs/catalog")]
    public static async Task<IReadOnlyList<ExtensionPackCatalogItemView>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        ExtensionPackStore packStore,
        McpServerStore mcpStore,
        CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var installedSlugs = (await packStore.ListAsync(org, ct)).Select(p => p.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingMcp = (await mcpStore.ListAsync(org, ct)).Select(s => s.Slug).ToHashSet(StringComparer.Ordinal);
        var existingSkills = await SkillStore.ListLibraryNamesAsync(session, caller.OrgId, ct);

        return
        [
            .. ExtensionPackCatalog.All.Select(p => new ExtensionPackCatalogItemView(
                p.Slug,
                p.Name,
                p.PackVersion,
                p.Description,
                p.Author,
                p.Homepage,
                p.Category,
                installedSlugs.Contains(p.Slug),
                ExtensionPackMapper.SummarizeServers(p, existingMcp),
                ExtensionPackMapper.SummarizeSkills(p, existingSkills),
                ExtensionCapabilitiesView.Of(p.Capabilities),
                p.Warnings)),
        ];
    }
}

public static class AdminPreviewExtensionPackEndpoint
{
    public static async Task<(ProblemDetails, ExtensionPackPreviewView?)> LoadAsync(
        [NotBody] Person caller,
        HttpRequest request,
        IQuerySession session,
        ExtensionPackStore packStore,
        McpServerStore mcpStore,
        CancellationToken ct)
    {
        var (pack, sourceKind, _, error) = await ExtensionPackMapper.ReadPreviewOrInstallAsync(request, ct);
        if (error is not null || pack is null)
            return (Refusals.BadRequest(error ?? "Invalid extension pack."), null);

        var org = new OrgId(caller.OrgId);
        var packExists = await packStore.FindBySlugAsync(org, pack.Slug, ct) is not null;
        var existingMcp = (await mcpStore.ListAsync(org, ct)).Select(s => s.Slug).ToHashSet(StringComparer.Ordinal);
        var existingSkills = await SkillStore.ListLibraryNamesAsync(session, caller.OrgId, ct);

        return (WolverineContinue.NoProblems, new ExtensionPackPreviewView(
            InvisibleUnicode.Sanitize(pack.Slug),
            InvisibleUnicode.Sanitize(pack.Name),
            InvisibleUnicode.Sanitize(pack.PackVersion),
            InvisibleUnicode.Sanitize(pack.Description),
            pack.Author is null ? null : InvisibleUnicode.Sanitize(pack.Author),
            pack.Homepage is null ? null : InvisibleUnicode.Sanitize(pack.Homepage),
            InvisibleUnicode.Sanitize(pack.Category),
            sourceKind,
            packExists,
            ExtensionPackMapper.SummarizeServers(pack, existingMcp),
            ExtensionPackMapper.SummarizeSkills(pack, existingSkills),
            ExtensionCapabilitiesView.Of(pack.Capabilities),
            [.. pack.Warnings.Select(InvisibleUnicode.Sanitize)],
            CapabilityDisclosureView.Of(CapabilityDisclosure.DisclosePack(pack))));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/extension-packs/preview")]
    public static ExtensionPackPreviewView Post([NotBody] ExtensionPackPreviewView preview) => preview;
}

public sealed class ExtensionPackInstallOp(
    ExtensionPack Pack,
    IReadOnlyList<AdminPutMcpEndpoint.Plan> McpPlans,
    IReadOnlyList<SkillChange> SkillChanges) : IMartenOp
{
    public void Execute(IDocumentSession session)
    {
        var seenDest = new HashSet<(string Host, int Port)>();
        foreach (var plan in McpPlans)
        {
            plan.Prepared.Execute(session);
            if (plan.NewDestination is { } dest && seenDest.Add((dest.Host, dest.Port)))
                session.Insert(dest);
            if (plan.DestinationAudit is { } destAudit)
                session.Insert(destAudit);
        }

        foreach (var sc in SkillChanges)
            new SkillChangeOp(sc).Execute(session);

        session.Insert(Pack);
    }

    public Task ExecuteAsync(IDocumentSession session, CancellationToken ct)
    {
        Execute(session);
        return Task.CompletedTask;
    }
}

public static class AdminInstallExtensionPackEndpoint
{
    public sealed record InstallPlan(
        ExtensionPack Pack,
        IReadOnlyList<AdminPutMcpEndpoint.Plan> McpPlans,
        IReadOnlyList<SkillChange> SkillChanges,
        IReadOnlyDictionary<string, McpServer> ServersBySlug);

    public static async Task<(ProblemDetails, InstallPlan?)> LoadAsync(
        [NotBody] Person caller,
        HttpRequest request,
        IQuerySession session,
        ExtensionPackStore packStore,
        McpServerStore mcpStore,
        IMcpClient mcpClient,
        IMcpStdioClient stdioClient,
        IMcpOAuthClient oauthClient,
        SecretKey key,
        PublicUrl publicUrl,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        TimeProvider clock,
        CancellationToken ct)
    {
        var (parsed, sourceKind, options, error) = await ExtensionPackMapper.ReadPreviewOrInstallAsync(request, ct);
        if (error is not null || parsed is null)
            return (Refusals.BadRequest(error ?? "Invalid extension pack."), null);

        var trustRaw = string.IsNullOrWhiteSpace(options?.Trust) ? "untrusted" : options.Trust.Trim();
        if (!McpRules.TryParseTrustLevel(trustRaw, out _))
            return (Refusals.BadRequest("Trust must be 'trusted' or 'untrusted'."), null);

        var org = new OrgId(caller.OrgId);
        if (await packStore.FindBySlugAsync(org, parsed.Slug, ct) is not null)
            return (Refusals.Conflict($"Extension pack \"{parsed.Slug}\" is already installed. Uninstall it first to reinstall."), null);

        if (await packStore.CountAsync(org, ct) >= ExtensionPackRules.MaxPacksPerOrg)
            return (Refusals.BadRequest($"At most {ExtensionPackRules.MaxPacksPerOrg} extension packs may be installed per organization."), null);

        var existingMcp = (await mcpStore.ListAsync(org, ct)).Select(s => s.Slug).ToHashSet(StringComparer.Ordinal);
        foreach (var srv in parsed.McpServers)
        {
            if (existingMcp.Contains(srv.Slug))
                return (Refusals.Conflict($"MCP server \"{srv.Slug}\" already exists in this organization."), null);
        }

        var existingSkills = await SkillStore.ListLibraryNamesAsync(session, caller.OrgId, ct);
        foreach (var sk in parsed.Skills)
        {
            if (existingSkills.Contains(sk.Name))
                return (Refusals.Conflict($"Library skill \"{sk.Name}\" already exists in this organization."), null);
        }

        var mcpPlans = new List<AdminPutMcpEndpoint.Plan>(parsed.McpServers.Count);
        var serversBySlug = new Dictionary<string, McpServer>(StringComparer.Ordinal);
        foreach (var srv in parsed.McpServers)
        {
            string? secret = null;
            if (options?.ServerSecrets is not null && options.ServerSecrets.TryGetValue(srv.Slug, out var providedSecret))
                secret = providedSecret;

            Dictionary<string, string?>? envInput = null;
            if (srv.Transport == McpTransportKind.Stdio)
            {
                envInput = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var k in srv.SecretEnvKeys)
                {
                    if (options?.ServerEnvSecrets is not null
                        && options.ServerEnvSecrets.TryGetValue(srv.Slug, out var srvEnv)
                        && srvEnv.TryGetValue(k, out var val)
                        && !string.IsNullOrEmpty(val))
                    {
                        envInput[k] = val;
                    }
                    else
                    {
                        return (Refusals.BadRequest($"Enter a value for required secret {srv.Slug}:{k}."), null);
                    }
                }
            }

            Dictionary<string, string>? plainEnv = new(srv.PlainEnv, StringComparer.Ordinal);
            if (options?.ServerPlainEnv is not null && options.ServerPlainEnv.TryGetValue(srv.Slug, out var extraPlain))
            {
                foreach (var kv in extraPlain)
                    plainEnv[kv.Key] = kv.Value;
            }

            var oauthClientId = options?.ServerOAuthClientIds is not null && options.ServerOAuthClientIds.TryGetValue(srv.Slug, out var cid)
                ? cid
                : null;
            var oauthScopes = options?.ServerOAuthScopes is not null && options.ServerOAuthScopes.TryGetValue(srv.Slug, out var sc)
                ? sc
                : srv.OAuthScopes;

            var input = new McpServerInput(
                Name: srv.Name,
                Url: srv.Url,
                AuthKind: McpRules.ToWireAuthKind(srv.AuthKind),
                AuthHeaderName: srv.AuthHeaderName,
                Secret: secret,
                Enabled: true,
                Transport: McpRules.ToWireTransportKind(srv.Transport),
                Command: srv.Command,
                Args: [.. srv.Args],
                Env: envInput,
                PlainEnv: plainEnv,
                Trust: trustRaw,
                OAuthClientId: oauthClientId,
                OAuthScopes: oauthScopes);

            var (mcpErr, mcpPlan) = await AdminPutMcpEndpoint.LoadAsync(
                srv.Slug,
                input,
                caller,
                mcpStore,
                mcpClient,
                stdioClient,
                oauthClient,
                key,
                publicUrl,
                destinations,
                resolver,
                floor,
                clock,
                ct);
            if (!ReferenceEquals(mcpErr, WolverineContinue.NoProblems) || mcpPlan is null)
                return (mcpErr, null);

            mcpPlans.Add(mcpPlan);
            serversBySlug[srv.Slug] = mcpPlan.Prepared.Server;
        }

        var skillChanges = new List<SkillChange>(parsed.Skills.Count);
        var now = clock.GetUtcNow();
        if (parsed.Skills.Count > 0)
        {
            var (gate, target) = await SkillStore.ImportTargetAsync(session, default, "library", null, caller, ct);
            if (gate != SkillGate.Allowed)
                return (gate.Problem(), null);

            var allAgents = options?.AllAgents ?? true;
            var sharedAgents = options?.SharedAgents ?? [];

            foreach (var sk in parsed.Skills)
            {
                var reads = await SkillStore.ImportReadsAsync(session, caller.OrgId, default, SkillReach.Library, sk.Name, ct);
                var (answer, write) = SkillStore.Import(
                    default,
                    target,
                    reads,
                    sk,
                    caller,
                    now,
                    explicitAssignment: true,
                    allAgents: allAgents,
                    sharedAgents: sharedAgents);
                if (answer != SkillActAnswer.Done || write is null)
                    return (answer.Problem(), null);
                skillChanges.Add(write);
            }
        }

        var pack = new ExtensionPack
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            Slug = parsed.Slug,
            Name = parsed.Name,
            PackVersion = parsed.PackVersion,
            Description = parsed.Description,
            Author = parsed.Author,
            Homepage = parsed.Homepage,
            Category = parsed.Category,
            SourceKind = sourceKind,
            Enabled = true,
            McpServerSlugs = [.. parsed.McpServers.Select(s => s.Slug)],
            SkillIds = [.. skillChanges.Where(s => s.Head is not null).Select(s => s.Head!.Id)],
            SkillNames = [.. parsed.Skills.Select(s => s.Name)],
            Capabilities = parsed.Capabilities,
            InstalledAt = now,
            UpdatedAt = now,
            InstalledBy = caller.Id,
        };

        return (WolverineContinue.NoProblems, new InstallPlan(pack, mcpPlans, skillChanges, serversBySlug));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/extension-packs/install")]
    public static (ExtensionPackView, ExtensionPackInstallOp, Insert<OrgAudit>) Post(
        [NotBody] Person caller,
        [NotBody] InstallPlan plan,
        TimeProvider clock)
    {
        var audit = OrgAudit.Of(caller.OrgId, OrgAuditKind.ExtensionPackInstalled, caller.Id, clock.GetUtcNow());
        var op = new ExtensionPackInstallOp(plan.Pack, plan.McpPlans, plan.SkillChanges);
        return (ExtensionPackView.Of(plan.Pack, plan.ServersBySlug), op, Storage.Insert(audit));
    }
}

public sealed class ExtensionPackToggleOp(ExtensionPack Pack, IReadOnlyList<McpServer> Servers) : IMartenOp
{
    public void Execute(IDocumentSession session)
    {
        session.Store(Pack);
        foreach (var s in Servers)
            session.Store(s);
    }

    public Task ExecuteAsync(IDocumentSession session, CancellationToken ct)
    {
        Execute(session);
        return Task.CompletedTask;
    }
}

public static class AdminToggleExtensionPackEndpoint
{
    public sealed record TogglePlan(ExtensionPack Pack, IReadOnlyList<McpServer> Servers);

    public static async Task<(ProblemDetails, TogglePlan?)> LoadAsync(
        string slug,
        ExtensionPackEnabledInput? input,
        [NotBody] Person caller,
        ExtensionPackStore packStore,
        McpServerStore mcpStore,
        CancellationToken ct)
    {
        if (input?.Enabled is null)
            return (Refusals.BadRequest("Say whether the extension pack is enabled."), null);

        var org = new OrgId(caller.OrgId);
        var pack = await packStore.FindBySlugAsync(org, slug, ct);
        if (pack is null)
            return (Refusals.NotFound(), null);

        var allServers = await mcpStore.ListAsync(org, ct);
        var ownedSlugs = (pack.McpServerSlugs ?? []).ToHashSet(StringComparer.Ordinal);
        var ownedServers = allServers.Where(s => ownedSlugs.Contains(s.Slug)).ToList();
        return (WolverineContinue.NoProblems, new TogglePlan(pack, ownedServers));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/extension-packs/{slug}/enabled")]
    public static async Task<(ExtensionPackView, ExtensionPackToggleOp)> Put(
        ExtensionPackEnabledInput input,
        [NotBody] TogglePlan plan,
        IMcpStdioClient stdioClient,
        IMcpHealthTracker health,
        TimeProvider clock,
        CancellationToken ct)
    {
        var enabled = input.Enabled!.Value;
        var now = clock.GetUtcNow();
        plan.Pack.Enabled = enabled;
        plan.Pack.UpdatedAt = now;

        var org = new OrgId(plan.Pack.OrgId);
        foreach (var srv in plan.Servers)
        {
            srv.Enabled = enabled;
            srv.UpdatedAt = now;
            health.ResetServer(org, srv.Slug);
            if (srv.Transport == McpTransportKind.Stdio)
                await stdioClient.EvictAsync(org, srv.Slug, ct);
        }

        var bySlug = plan.Servers.ToDictionary(s => s.Slug, StringComparer.Ordinal);
        return (ExtensionPackView.Of(plan.Pack, bySlug), new ExtensionPackToggleOp(plan.Pack, plan.Servers));
    }
}

public static class AdminDeleteExtensionPackEndpoint
{
    public sealed record DeletePlan(
        ExtensionPack Pack,
        IReadOnlyList<McpServer> Servers,
        IReadOnlyList<SkillChange> SkillErases);

    public static async Task<(ProblemDetails, DeletePlan?)> LoadAsync(
        string slug,
        [FromQuery] bool removeSkills,
        [NotBody] Person caller,
        IQuerySession session,
        ExtensionPackStore packStore,
        McpServerStore mcpStore,
        CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var pack = await packStore.FindBySlugAsync(org, slug, ct);
        if (pack is null)
            return (Refusals.NotFound(), null);

        var ownedSlugs = (pack.McpServerSlugs ?? []).ToHashSet(StringComparer.Ordinal);
        var servers = (await mcpStore.ListAsync(org, ct)).Where(s => ownedSlugs.Contains(s.Slug)).ToList();

        var skillErases = new List<SkillChange>();
        if (removeSkills)
        {
            foreach (var skillId in pack.SkillIds ?? [])
            {
                var (gate, target) = await SkillStore.ActTargetAsync(session, skillId, caller, SkillAct.Erase, ct);
                if (gate == SkillGate.Allowed && target.Skill is not null)
                    skillErases.Add(SkillStore.Erase(target));
            }
        }

        return (WolverineContinue.NoProblems, new DeletePlan(pack, servers, skillErases));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/extension-packs/{slug}"), EmptyResponse]
    public static async Task<OutgoingMessages> Delete(
        [NotBody] Person caller,
        [NotBody] DeletePlan plan,
        IDocumentSession session,
        IMcpStdioClient stdioClient,
        IMcpHealthTracker health,
        McpServerStore serverStore,
        McpOAuthTokenStore tokenStore,
        OAuthRevocationStore revocations,
        ISandboxClient sandbox,
        TimeProvider clock,
        CancellationToken ct)
    {
        var org = new OrgId(plan.Pack.OrgId);
        var now = clock.GetUtcNow();
        var outgoing = new OutgoingMessages();
        foreach (var server in plan.Servers)
        {
            var revMsgs = await McpServerDeletion.StageTokenRevocationsAndDeleteAsync(
                session, tokenStore, serverStore, revocations, server, now, ct);
            foreach (var msg in revMsgs)
                outgoing.Add(msg);
            session.Delete(server);
            if (server.SecretBlobId is { } blobId)
                session.Delete<SecretBlob>(blobId);
            health.ResetServer(org, server.Slug);
            if (server.Transport == McpTransportKind.Stdio)
            {
                await stdioClient.EvictAsync(org, server.Slug, ct);
                try
                {
                    await sandbox.DeleteWorkspaceAsync(WorkspaceKey.ForMcp(server.OrgId, server.Slug), ct);
                }
                catch (SandboxUnavailableException)
                {
                    // Best-effort cleanup of the isolated sandbox microVM; deletion succeeds even if sandbox is down.
                }
            }
        }

        foreach (var erase in plan.SkillErases)
            new SkillChangeOp(erase).Execute(session);

        session.Delete(plan.Pack);
        session.Insert(OrgAudit.Of(caller.OrgId, OrgAuditKind.ExtensionPackRemoved, caller.Id, now));
        return outgoing;
    }
}
