using Meshstead.Providers;
using Meshstead.Providers.Anthropic;
using Meshstead.Providers.Gemini;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record TestProviderRequest(string? Name, string Kind, string? BaseUrl, string? ApiKey)
{
    /// <summary>Leaves the key out, so the record never prints it.</summary>
    public override string ToString() => $"{nameof(TestProviderRequest)} {{ Name = {Name}, Kind = {Kind}, BaseUrl = {BaseUrl} }}";
}

public static class TestProviderEndpoint
{
    public const string ConfiguredProviderMessage = "Configured providers cannot be overridden or probed with custom settings.";
    public const string StoredKeyMismatchMessage = "Cannot reuse a stored API key when the provider kind or base URL has changed.";

    public static Task<ResolvedProvider?> LoadAsync(TestProviderRequest cmd, ProviderDirectory directory, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(cmd.Name)
            ? Task.FromResult<ResolvedProvider?>(null)
            : directory.FindAsync(cmd.Name.Trim(), ct);

    public static async Task<ProblemDetails> ValidateAsync(
        TestProviderRequest cmd,
        [NotBody] ResolvedProvider? existing,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cmd.Kind))
            return Refusals.BadRequest("Provider kind is required.");

        var kind = cmd.Kind.Trim();
        if (!string.Equals(kind, ProviderKinds.OpenAiCompatible, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(kind, ProviderKinds.Anthropic, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(kind, ProviderKinds.Gemini, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(kind, ProviderKinds.Echo, StringComparison.OrdinalIgnoreCase))
        {
            return Refusals.BadRequest($"Unsupported provider kind '{kind}'.");
        }

        var hasName = !string.IsNullOrWhiteSpace(cmd.Name);

        if (hasName && existing is { Source: ProviderDirectory.FromConfig })
            return Refusals.BadRequest(ConfiguredProviderMessage);

        var keylessLocal = string.Equals(kind, ProviderKinds.OpenAiCompatible, StringComparison.OrdinalIgnoreCase)
            && LocalProviderDiscovery.IsAllowedLocalProviderUrl(cmd.BaseUrl);

        if (string.IsNullOrWhiteSpace(cmd.ApiKey))
        {
            if (hasName)
            {
                if (existing is null)
                    return Refusals.BadRequest($"Provider '{cmd.Name!.Trim()}' was not found.");

                if (!string.Equals(existing.Kind, kind, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(NormalizeBaseUrl(existing.BaseUrl, existing.Kind), NormalizeBaseUrl(cmd.BaseUrl, kind), StringComparison.Ordinal))
                {
                    return Refusals.BadRequest(StoredKeyMismatchMessage);
                }

                if (existing.KeyUnreadable)
                    return Refusals.BadRequest(ProviderDirectory.UnreadableKey(existing.Name));

                if (string.IsNullOrEmpty(existing.ApiKey)
                    && !keylessLocal
                    && !string.Equals(kind, ProviderKinds.Echo, StringComparison.OrdinalIgnoreCase))
                {
                    return Refusals.BadRequest("An API key is required.");
                }
            }
            else if (!keylessLocal && !string.Equals(kind, ProviderKinds.Echo, StringComparison.OrdinalIgnoreCase))
            {
                return Refusals.BadRequest("An API key is required.");
            }
        }

        if (string.Equals(kind, ProviderKinds.OpenAiCompatible, StringComparison.OrdinalIgnoreCase))
        {
            if (!ProviderRules.ValidBaseUrl(cmd.BaseUrl?.Trim()))
                return Refusals.BadRequest("A provider's address is an absolute http or https URL.");
            var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(cmd.BaseUrl, resolver, floor, allowQuery: false, ct);
            if (urlErr is not null)
                return Refusals.BadRequest(urlErr);
        }

        if ((string.Equals(kind, ProviderKinds.Anthropic, StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, ProviderKinds.Gemini, StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(cmd.BaseUrl))
        {
            if (!ProviderRules.ValidBaseUrl(cmd.BaseUrl.Trim()))
                return Refusals.BadRequest("A provider's address is an absolute http or https URL.");
            var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(cmd.BaseUrl, resolver, floor, allowQuery: false, ct);
            if (urlErr is not null)
                return Refusals.BadRequest(urlErr);
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/providers/test")]
    public static Task<ProviderTestResult> Post(
        TestProviderRequest cmd,
        [NotBody] ResolvedProvider? existing,
        IProviderConnectionTester tester,
        CancellationToken ct)
    {
        var kind = cmd.Kind.Trim();
        var effectiveKey = !string.IsNullOrWhiteSpace(cmd.ApiKey)
            ? cmd.ApiKey.Trim()
            : existing?.ApiKey;
        var effectiveBaseUrl = string.IsNullOrWhiteSpace(cmd.BaseUrl)
            && string.Equals(kind, ProviderKinds.Anthropic, StringComparison.OrdinalIgnoreCase)
            ? AnthropicEndpoint.DefaultBaseUrl
            : string.IsNullOrWhiteSpace(cmd.BaseUrl) && string.Equals(kind, ProviderKinds.Gemini, StringComparison.OrdinalIgnoreCase)
                ? GeminiEndpoint.DefaultBaseUrl
                : cmd.BaseUrl?.Trim();

        return tester.TestAsync(kind, effectiveBaseUrl, effectiveKey, ct);
    }

    private static string NormalizeBaseUrl(string? baseUrl, string kind)
    {
        var trimmed = baseUrl?.Trim().TrimEnd('/') ?? "";
        if (trimmed.Length == 0 && string.Equals(kind, ProviderKinds.Anthropic, StringComparison.OrdinalIgnoreCase))
            trimmed = AnthropicEndpoint.DefaultBaseUrl.TrimEnd('/');
        else if (trimmed.Length == 0 && string.Equals(kind, ProviderKinds.Gemini, StringComparison.OrdinalIgnoreCase))
            trimmed = GeminiEndpoint.DefaultBaseUrl.TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return $"{uri.Scheme.ToLowerInvariant()}://{uri.Authority.ToLowerInvariant()}{uri.AbsolutePath.TrimEnd('/')}{uri.Query}";
        return trimmed.ToLowerInvariant();
    }
}
