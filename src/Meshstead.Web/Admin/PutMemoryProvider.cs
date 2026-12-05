using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record PutMemoryProvider(
    string ProviderKind,
    string? BaseUrl,
    string? BankPrefix,
    string? ApiKey,
    string? Mode,
    int? TimeoutSeconds)
{
    /// <summary>Leaves the key out so the record never prints it.</summary>
    public override string ToString() =>
        $"{nameof(PutMemoryProvider)} {{ ProviderKind = {ProviderKind}, BaseUrl = {BaseUrl}, BankPrefix = {BankPrefix}, Mode = {Mode}, TimeoutSeconds = {TimeoutSeconds} }}";
}

public static class PutMemoryProviderEndpoint
{
    public const int MaxBankPrefixLength = 64;
    public const string InvalidProviderKind = "Choose None, Hindsight, Honcho, or GenericHttp.";
    public const string InvalidBaseUrl = "Base URL must be a full http or https address with no name, password, query, or fragment.";
    public const string InvalidBankPrefix = "Bank prefix may be at most 64 characters and use only letters, digits, '.', '_', ':', or '-'.";
    public const string InvalidMode = "Mode must be Augment or ReplaceRecall.";
    public static readonly string InvalidTimeout = $"Timeout must be between {ExternalMemoryConfig.MinTimeoutSeconds} and {ExternalMemoryConfig.MaxTimeoutSeconds} seconds.";
    public static readonly string ShortKey = $"An API key is at least {SecretForms.MinLength} characters.";
    public const string KeyCharacters = "An API key holds only printable characters with no spaces.";

    public static Task<ExternalMemoryConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ExternalMemoryConfig>(caller.OrgId, ct);

    public static ProblemDetails Validate(PutMemoryProvider cmd)
    {
        if (cmd is null || !Enum.TryParse<ExternalMemoryProviderKind>(cmd.ProviderKind, ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
            return Refusals.BadRequest(InvalidProviderKind);

        if (kind == ExternalMemoryProviderKind.None)
            return WolverineContinue.NoProblems;

        if (!ValidBaseUrl(cmd.BaseUrl))
            return Refusals.BadRequest(InvalidBaseUrl);

        if (!ValidBankPrefix(cmd.BankPrefix))
            return Refusals.BadRequest(InvalidBankPrefix);

        if (!string.IsNullOrWhiteSpace(cmd.Mode)
            && (!Enum.TryParse<ExternalMemoryMode>(cmd.Mode, ignoreCase: true, out var mode) || !Enum.IsDefined(mode)))
            return Refusals.BadRequest(InvalidMode);

        if (cmd.TimeoutSeconds is { } t && (t < ExternalMemoryConfig.MinTimeoutSeconds || t > ExternalMemoryConfig.MaxTimeoutSeconds))
            return Refusals.BadRequest(InvalidTimeout);

        if (ValidateApiKey(cmd.ApiKey) is { } keyError)
            return Refusals.BadRequest(keyError);

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/memory-provider"), EmptyResponse]
    public static IStorageAction<ExternalMemoryConfig> Put(
        PutMemoryProvider cmd,
        [NotBody] ExternalMemoryConfig? existing,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock)
    {
        var kind = Enum.Parse<ExternalMemoryProviderKind>(cmd.ProviderKind, ignoreCase: true);
        if (kind == ExternalMemoryProviderKind.None)
            return existing is null ? Storage.Nothing<ExternalMemoryConfig>() : Storage.Delete(existing);

        var normalizedUrl = cmd.BaseUrl!.Trim().TrimEnd('/');
        var reuseExistingKey = SameOriginAndProvider(existing, kind, normalizedUrl);

        var config = existing ?? new ExternalMemoryConfig { OrgId = caller.OrgId };
        config.ProviderKind = kind;
        config.BaseUrl = normalizedUrl;
        config.BankPrefix = string.IsNullOrWhiteSpace(cmd.BankPrefix) ? null : cmd.BankPrefix.Trim();
        config.Mode = string.IsNullOrWhiteSpace(cmd.Mode)
            ? ExternalMemoryMode.Augment
            : Enum.Parse<ExternalMemoryMode>(cmd.Mode, ignoreCase: true);
        config.TimeoutSeconds = cmd.TimeoutSeconds ?? ExternalMemoryConfig.DefaultTimeoutSeconds;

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

        config.UpdatedAt = clock.GetUtcNow();
        config.UpdatedBy = caller.Id;
        return Storage.Store(config);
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
        return trimmed.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or ':' or '-');
    }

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
