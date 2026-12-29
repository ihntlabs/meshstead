using Marten;
using Meshstead.Agents;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record PutMemoryBankMapping(
    string? Id,
    string TargetKind,
    Guid TargetId,
    string? AgentId,
    string BankId,
    bool ReadOnly = true,
    bool ExcludePrivateWrites = false);

public sealed record PutMemoryProvider(
    string ProviderKind,
    string? BaseUrl,
    string? BankPrefix,
    string? ApiKey,
    string? Mode,
    int? TimeoutSeconds,
    bool? IsolatePrivateByAgent = null,
    List<PutMemoryBankMapping>? BankMappings = null,
    string? McpServerSlug = null,
    string? McpRecallTool = null,
    string? McpRecallQueryArg = null,
    string? McpRetainTool = null,
    string? McpRetainTextArg = null,
    string? McpScopeArg = null,
    string? McpForgetTool = null,
    string? McpForgetIdArg = null)
{
    /// <summary>Leaves the key out so the record never prints it.</summary>
    public override string ToString() =>
        $"{nameof(PutMemoryProvider)} {{ ProviderKind = {ProviderKind}, BaseUrl = {BaseUrl}, BankPrefix = {BankPrefix}, Mode = {Mode}, TimeoutSeconds = {TimeoutSeconds}, IsolatePrivateByAgent = {IsolatePrivateByAgent}, BankMappings = {BankMappings?.Count ?? 0}, McpServerSlug = {McpServerSlug}, McpRecallTool = {McpRecallTool}, McpRetainTool = {McpRetainTool}, McpForgetTool = {McpForgetTool} }}";
}

public sealed record PutMemoryProviderLoaded(
    Guid OrgId,
    ExternalMemoryConfig? Existing,
    IReadOnlySet<Guid> PersonIds,
    IReadOnlySet<Guid> RoomIds,
    IReadOnlySet<Guid> GroupIds,
    IReadOnlySet<string> AgentIds,
    IReadOnlyDictionary<string, McpServer> McpServersBySlug);

public static class PutMemoryProviderEndpoint
{
    public const int MaxBankPrefixLength = 64;
    public const int MaxMcpArgLength = 64;
    public const string InvalidProviderKind = "Choose None, Hindsight, or Mcp.";
    public const string InvalidMcpServer = "Select a configured MCP server.";
    public const string InvalidMcpRecallTool = "Select a recall tool from the chosen MCP server.";
    public const string InvalidMcpRetainTool = "The selected retain tool was not found on the chosen MCP server.";
    public const string InvalidMcpForgetTool = "The selected forget tool was not found on the chosen MCP server.";
    public const string InvalidMcpArg = "MCP argument names must be 1 to 64 characters using letters, digits, '_', or '-'.";
    public const string InvalidBaseUrl = "Base URL must be a full http or https address with no name, password, query, or fragment.";
    public const string InvalidBankPrefix = "Bank prefix may be at most 64 characters and use only letters, digits, '.', '_', ':', or '-'.";
    public const string InvalidMode = "Mode must be Augment or ReplaceRecall.";
    public static readonly string InvalidTimeout = $"Timeout must be between {ExternalMemoryConfig.MinTimeoutSeconds} and {ExternalMemoryConfig.MaxTimeoutSeconds} seconds.";
    public static readonly string ShortKey = $"An API key is at least {SecretForms.MinLength} characters.";
    public const string KeyCharacters = "An API key holds only printable characters with no spaces.";
    public static readonly string TooManyMappings = $"At most {ExternalMemoryConfig.MaxBankMappings} bank mappings may be configured.";
    public const string InvalidMappingTargetKind = "Bank mapping targetKind must be 'private', 'room', 'org', or 'group'.";
    public const string InvalidMappingTarget = "Bank mapping target was not found in this organization.";
    public const string InvalidMappingAgent = "Bank mapping agent was not found in this organization.";
    public const string InvalidMappingBankId = "Bank ID must be 1 to 128 characters and use only letters, digits, '.', '_', ':', or '-'.";
    public const string ConflictingPrimaryMapping = "Only one non-read-only primary bank override may be configured for the same target and agent.";

    public static async Task<PutMemoryProviderLoaded> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var existingRead = batch.Load<ExternalMemoryConfig>(caller.OrgId);
        var peopleRead = batch.Query<Person>().Where(p => p.OrgId == caller.OrgId).Select(p => p.Id).ToList();
        var roomsRead = batch.Query<Room>().Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.DeletingAt == null).Select(r => r.Id).ToList();
        var groupsRead = batch.Query<OrgGroup>().Where(g => g.OrgId == caller.OrgId).Select(g => g.Id).ToList();
        var agentsRead = batch.Query<AgentDefinition>().Where(a => a.OrgId == caller.OrgId).Select(a => a.Id).ToList();
        var mcpRead = batch.Query<McpServer>().Where(m => m.OrgId == caller.OrgId).ToList();
        await batch.Execute(ct);

        var mcpMap = new Dictionary<string, McpServer>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in await mcpRead)
            mcpMap[server.Slug] = server;

        return new PutMemoryProviderLoaded(
            caller.OrgId,
            await existingRead,
            (await peopleRead).ToHashSet(),
            (await roomsRead).ToHashSet(),
            (await groupsRead).ToHashSet(),
            (await agentsRead).ToHashSet(StringComparer.OrdinalIgnoreCase),
            mcpMap);
    }

    public static ProblemDetails Validate(PutMemoryProvider cmd, [NotBody] PutMemoryProviderLoaded loaded)
    {
        if (cmd is null || !Enum.TryParse<ExternalMemoryProviderKind>(cmd.ProviderKind, ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
            return Refusals.BadRequest(InvalidProviderKind);

        if (kind == ExternalMemoryProviderKind.None)
            return WolverineContinue.NoProblems;

        if (kind == ExternalMemoryProviderKind.Mcp)
        {
            var slug = cmd.McpServerSlug?.Trim();
            if (string.IsNullOrWhiteSpace(slug) || !loaded.McpServersBySlug.TryGetValue(slug, out var server))
                return Refusals.BadRequest(InvalidMcpServer);

            var recallTool = cmd.McpRecallTool?.Trim();
            if (string.IsNullOrWhiteSpace(recallTool) || !HasTool(server, recallTool))
                return Refusals.BadRequest(InvalidMcpRecallTool);

            var retainTool = cmd.McpRetainTool?.Trim();
            if (!string.IsNullOrWhiteSpace(retainTool) && !HasTool(server, retainTool))
                return Refusals.BadRequest(InvalidMcpRetainTool);

            var forgetTool = cmd.McpForgetTool?.Trim();
            if (!string.IsNullOrWhiteSpace(forgetTool) && !HasTool(server, forgetTool))
                return Refusals.BadRequest(InvalidMcpForgetTool);

            if (!ValidMcpArg(cmd.McpRecallQueryArg) || !ValidMcpArg(cmd.McpRetainTextArg) || !ValidMcpArg(cmd.McpScopeArg) || !ValidMcpArg(cmd.McpForgetIdArg))
                return Refusals.BadRequest(InvalidMcpArg);
        }
        else
        {
            if (!ValidBaseUrl(cmd.BaseUrl))
                return Refusals.BadRequest(InvalidBaseUrl);

            if (ValidateApiKey(cmd.ApiKey) is { } keyError)
                return Refusals.BadRequest(keyError);
        }

        if (!ValidBankPrefix(cmd.BankPrefix))
            return Refusals.BadRequest(InvalidBankPrefix);

        if (!string.IsNullOrWhiteSpace(cmd.Mode)
            && (!Enum.TryParse<ExternalMemoryMode>(cmd.Mode, ignoreCase: true, out var mode) || !Enum.IsDefined(mode)))
            return Refusals.BadRequest(InvalidMode);

        if (cmd.TimeoutSeconds is { } t && (t < ExternalMemoryConfig.MinTimeoutSeconds || t > ExternalMemoryConfig.MaxTimeoutSeconds))
            return Refusals.BadRequest(InvalidTimeout);

        if (ValidateBankMappings(cmd.BankMappings, loaded) is { } mappingError)
            return Refusals.BadRequest(mappingError);

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/memory-provider"), EmptyResponse]
    public static IStorageAction<ExternalMemoryConfig> Put(
        PutMemoryProvider cmd,
        [NotBody] PutMemoryProviderLoaded loaded,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock)
    {
        var existing = loaded.Existing;
        var kind = Enum.Parse<ExternalMemoryProviderKind>(cmd.ProviderKind, ignoreCase: true);
        if (kind == ExternalMemoryProviderKind.None)
            return existing is null ? Storage.Nothing<ExternalMemoryConfig>() : Storage.Delete(existing);

        var config = existing ?? new ExternalMemoryConfig { OrgId = caller.OrgId };
        config.ProviderKind = kind;
        config.BankPrefix = string.IsNullOrWhiteSpace(cmd.BankPrefix) ? null : cmd.BankPrefix.Trim();
        config.Mode = string.IsNullOrWhiteSpace(cmd.Mode)
            ? ExternalMemoryMode.Augment
            : Enum.Parse<ExternalMemoryMode>(cmd.Mode, ignoreCase: true);
        config.TimeoutSeconds = cmd.TimeoutSeconds ?? ExternalMemoryConfig.DefaultTimeoutSeconds;
        if (cmd.IsolatePrivateByAgent is { } isolate)
            config.IsolatePrivateByAgent = isolate;
        if (cmd.BankMappings is not null)
        {
            config.BankMappings = cmd.BankMappings.Select(m => new ExternalMemoryBankMapping
            {
                Id = string.IsNullOrWhiteSpace(m.Id) ? Guid.NewGuid().ToString("N") : m.Id.Trim(),
                TargetKind = m.TargetKind.Trim().ToLowerInvariant(),
                TargetId = m.TargetId,
                AgentId = string.IsNullOrWhiteSpace(m.AgentId) ? null : m.AgentId.Trim(),
                BankId = m.BankId.Trim(),
                ReadOnly = m.ReadOnly,
                ExcludePrivateWrites = m.ExcludePrivateWrites,
            }).ToList();
        }

        if (kind == ExternalMemoryProviderKind.Mcp)
        {
            config.BaseUrl = null;
            config.EncryptedApiKey = null;
            config.ApiKeyLast4 = null;
            config.McpServerSlug = cmd.McpServerSlug!.Trim();
            config.McpRecallTool = cmd.McpRecallTool!.Trim();
            config.McpRecallQueryArg = TrimOrNull(cmd.McpRecallQueryArg);
            config.McpRetainTool = TrimOrNull(cmd.McpRetainTool);
            config.McpRetainTextArg = TrimOrNull(cmd.McpRetainTextArg);
            config.McpScopeArg = TrimOrNull(cmd.McpScopeArg);
            config.McpForgetTool = TrimOrNull(cmd.McpForgetTool);
            config.McpForgetIdArg = TrimOrNull(cmd.McpForgetIdArg);
        }
        else
        {
            var normalizedUrl = cmd.BaseUrl!.Trim().TrimEnd('/');
            var reuseExistingKey = SameOriginAndProvider(existing, kind, normalizedUrl);
            config.BaseUrl = normalizedUrl;
            config.McpServerSlug = null;
            config.McpRecallTool = null;
            config.McpRecallQueryArg = null;
            config.McpRetainTool = null;
            config.McpRetainTextArg = null;
            config.McpScopeArg = null;
            config.McpForgetTool = null;
            config.McpForgetIdArg = null;

            if (TrimmedKey(cmd.ApiKey) is { } key)
            {
                config.EncryptedApiKey = protector.Protect(key);
                config.ApiKeyLast4 = ProviderDirectory.Last4(key);
            }
            else if (!reuseExistingKey)
            {
                config.EncryptedApiKey = null;
                config.ApiKeyLast4 = null;
            }
        }

        config.UpdatedAt = clock.GetUtcNow();
        config.UpdatedBy = caller.Id;
        return Storage.Store(config);
    }

    internal static string? ValidateBankMappings(List<PutMemoryBankMapping>? mappings, PutMemoryProviderLoaded loaded)
    {
        if (mappings is null) return null;
        if (mappings.Count > ExternalMemoryConfig.MaxBankMappings)
            return TooManyMappings;

        var primaryOverrides = new HashSet<(string TargetKind, Guid TargetId, string AgentId)>();
        foreach (var m in mappings)
        {
            var kind = m.TargetKind?.Trim().ToLowerInvariant();
            if (kind is not ("private" or "room" or "org" or "group"))
                return InvalidMappingTargetKind;

            var targetExists = kind switch
            {
                "private" => loaded.PersonIds.Contains(m.TargetId),
                "room" => loaded.RoomIds.Contains(m.TargetId),
                "group" => loaded.GroupIds.Contains(m.TargetId),
                "org" => m.TargetId == loaded.OrgId,
                _ => false,
            };
            if (m.TargetId == Guid.Empty || !targetExists)
                return InvalidMappingTarget;

            var agentId = string.IsNullOrWhiteSpace(m.AgentId) ? "" : m.AgentId.Trim();
            if (agentId.Length > 0 && !loaded.AgentIds.Contains(agentId))
                return InvalidMappingAgent;

            if (!ValidBankId(m.BankId))
                return InvalidMappingBankId;

            if (!m.ReadOnly && !primaryOverrides.Add((kind, m.TargetId, agentId.ToLowerInvariant())))
                return ConflictingPrimaryMapping;
        }

        return null;
    }

    internal static bool ValidBankId(string? bankId)
    {
        if (string.IsNullOrWhiteSpace(bankId)) return false;
        var trimmed = bankId.Trim();
        if (trimmed.Length is < 1 or > ExternalMemoryBankMapping.MaxBankIdLength || trimmed.Contains("..", StringComparison.Ordinal))
            return false;
        return trimmed.All(IsAllowedBankChar);
    }

    internal static string? TrimmedKey(string? apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    internal static string? ValidateApiKey(string? apiKey)
    {
        if (TrimmedKey(apiKey) is not { } key) return null;
        if (key.Length < SecretForms.MinLength) return ShortKey;
        if (!key.All(c => c is > ' ' and < '\u007f')) return KeyCharacters;
        return null;
    }

    internal static bool ValidBaseUrl(string? url) =>
        url is not null
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && url.IndexOfAny(['@', '?', '#']) < 0;

    internal static bool ValidBankPrefix(string? bankPrefix)
    {
        if (string.IsNullOrWhiteSpace(bankPrefix)) return true;
        var trimmed = bankPrefix.Trim();
        if (trimmed.Length > MaxBankPrefixLength || trimmed.Contains("..", StringComparison.Ordinal))
            return false;
        return trimmed.All(IsAllowedBankChar);
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static bool HasTool(McpServer server, string remoteToolName) =>
        server.Tools?.Any(t => string.Equals(t.RemoteName, remoteToolName, StringComparison.Ordinal)) == true;

    internal static bool ValidMcpArg(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg)) return true;
        var trimmed = arg.Trim();
        if (trimmed.Length > MaxMcpArgLength) return false;
        return trimmed.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-');
    }

    private static bool IsAllowedBankChar(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or ':' or '-';

    internal static bool SameOriginAndProvider(ExternalMemoryConfig? existing, ExternalMemoryProviderKind targetKind, string? targetBaseUrl) =>
        existing is not null
        && existing.ProviderKind == targetKind
        && !string.IsNullOrWhiteSpace(existing.BaseUrl)
        && !string.IsNullOrWhiteSpace(targetBaseUrl)
        && Uri.TryCreate(existing.BaseUrl.Trim(), UriKind.Absolute, out var existingUri)
        && Uri.TryCreate(targetBaseUrl.Trim(), UriKind.Absolute, out var targetUri)
        && string.Equals(
            existingUri.GetLeftPart(UriPartial.Authority),
            targetUri.GetLeftPart(UriPartial.Authority),
            StringComparison.OrdinalIgnoreCase);
}
