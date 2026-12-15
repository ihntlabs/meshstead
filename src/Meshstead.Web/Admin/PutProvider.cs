using Marten;
using Microsoft.AspNetCore.Http;
using Meshstead.Providers.Anthropic;
using Meshstead.Providers.ChatGpt;
using Meshstead.Providers.Gemini;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>
/// The body of PUT /api/admin/providers/{name}. An empty or missing <c>ApiKey</c> keeps the provider's
/// current key ONLY when <c>Kind</c> and <c>BaseUrl</c> have not changed; changing <c>BaseUrl</c> or <c>Kind</c>
/// requires re-entering the API key (or setting <c>ClearKey = true</c> when switching to a keyless local runtime).
/// <c>Create</c> says the caller means a new provider: an existing name is then refused, never replaced.
/// </summary>
public sealed record PutProvider(string Kind, string? BaseUrl, string? ApiKey, bool Create = false, bool ClearKey = false)
{
    /// <summary>Leaves the key out, so the record never prints it.</summary>
    public override string ToString() => $"{nameof(PutProvider)} {{ Kind = {Kind}, BaseUrl = {BaseUrl}, ClearKey = {ClearKey} }}";
}

public static class PutProviderEndpoint
{
    public const string ClearKeyRequiresLocalMessage = "Clearing a stored API key is only allowed for a local keyless provider URL.";

    public static async Task<ProblemDetails> ValidateAsync(
        string name,
        PutProvider cmd,
        ProviderDirectory directory,
        [Entity("name", Required = false)] StoredProvider? existing,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (!ProviderRules.ValidName(name))
            return new ProblemDetails { Status = 400, Title = "A provider name is a lowercase slug: a letter, then 1-31 letters, digits or dashes." };
        if (ProviderRules.NotConfigured(name, directory) is { } configured) return configured;
        if (cmd.Kind is not (ProviderKinds.OpenAiCompatible or ProviderKinds.Anthropic or ProviderKinds.Gemini))
            return new ProblemDetails { Status = 400, Title = $"A provider's kind is '{ProviderKinds.OpenAiCompatible}', '{ProviderKinds.Anthropic}', or '{ProviderKinds.Gemini}'." };
        if (!ValidBaseUrl(cmd))
            return new ProblemDetails { Status = 400, Title = "A provider's address is an absolute http or https URL." };

        if (existing is not null && existing.Kind != cmd.Kind)
            return new ProblemDetails { Status = 400, Title = $"'{name}' is a different kind of provider." };

        var key = Key(cmd);
        // A shorter key couldn't be scrubbed from a provider's error, so it could leak into a reason or a log.
        if (key is { Length: < ProviderErrors.MinScrubbedLength })
            return new ProblemDetails { Status = 400, Title = $"A key is at least {ProviderErrors.MinScrubbedLength} characters." };

        if (cmd.ClearKey && key is null && !MayBeKeyless(cmd))
            return Refusals.BadRequest(ClearKeyRequiresLocalMessage);

        if (key is null && existing is null && !MayBeKeyless(cmd))
            return new ProblemDetails { Status = 400, Title = "A new provider needs an API key." };

        if (existing is not null && !string.IsNullOrEmpty(existing.ProtectedKey) && key is null && !cmd.ClearKey)
        {
            if (!SameBaseUrl(existing.BaseUrl, existing.Kind, cmd.BaseUrl, cmd.Kind))
                return Refusals.BadRequest(TestProviderEndpoint.StoredKeyMismatchMessage);
        }

        var effectiveBaseUrl = EffectiveBaseUrl(cmd);
        var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(effectiveBaseUrl, resolver, floor, allowQuery: false, ct);
        if (urlErr is not null)
            return Refusals.BadRequest(urlErr);

        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Saves a provider for the org, encrypting its key under the org lock and committing via Wolverine's transaction middleware. The key is never echoed back: the answer is an
    /// empty 204, and <c>GET /api/admin/provider-settings</c> shows only whether a key is set. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/providers/{name}")]
    public static async Task<IResult> Put(string name, PutProvider cmd, [NotBody] Person caller, ISecretProtector protector, TimeProvider clock,
        IDocumentSession session, ChatGptAccounts accounts, CancellationToken ct)
    {
        // Decided again under the org lock: a ChatGPT sign-in may have created this name since the endpoint loaded it.
        await accounts.LockOrgAsync(session, caller.OrgId, ct);
        var existing = await session.LoadAsync<StoredProvider>(name, ct);
        if (cmd.Create && existing is not null)
            return Results.Problem(statusCode: 409, title: $"A provider named {name} already exists.");
        if (existing is not null && existing.Kind != cmd.Kind)
            return Results.Problem(statusCode: 400, title: $"'{name}' is a different kind of provider.");
        var key = Key(cmd);
        if (key is null && existing is null && !MayBeKeyless(cmd))
            return Results.Problem(statusCode: 400, title: "A new provider needs an API key.");
        if (existing is not null && !string.IsNullOrEmpty(existing.ProtectedKey) && key is null && !cmd.ClearKey)
        {
            if (!SameBaseUrl(existing.BaseUrl, existing.Kind, cmd.BaseUrl, cmd.Kind))
                return Results.Problem(statusCode: 400, title: TestProviderEndpoint.StoredKeyMismatchMessage);
        }
        var provider = existing ?? new StoredProvider { Id = name };
        provider.OrgId = caller.OrgId;
        provider.Kind = cmd.Kind;
        provider.BaseUrl = EffectiveBaseUrl(cmd);
        if (key is not null)
        {
            provider.ProtectedKey = protector.Protect(key);
            provider.KeyLast4 = ProviderDirectory.Last4(key);
        }
        else if (cmd.ClearKey && MayBeKeyless(cmd))
        {
            provider.ProtectedKey = null;
            provider.KeyLast4 = null;
        }
        provider.UpdatedAt = clock.GetUtcNow();
        provider.UpdatedBy = caller.Id;
        session.Store(provider);
        return Results.NoContent();
    }

    internal static string EffectiveBaseUrl(PutProvider cmd) =>
        string.IsNullOrWhiteSpace(cmd.BaseUrl) && cmd.Kind == ProviderKinds.Anthropic ? AnthropicEndpoint.DefaultBaseUrl
        : string.IsNullOrWhiteSpace(cmd.BaseUrl) && cmd.Kind == ProviderKinds.Gemini ? GeminiEndpoint.DefaultBaseUrl
        : cmd.BaseUrl!.Trim();

    internal static bool SameBaseUrl(string? existingUrl, string existingKind, string? newUrl, string newKind)
    {
        var a = ProviderPresets.NormalizeUrlForCompare(
            string.IsNullOrWhiteSpace(existingUrl) && string.Equals(existingKind, ProviderKinds.Anthropic, StringComparison.OrdinalIgnoreCase)
                ? AnthropicEndpoint.DefaultBaseUrl
                : string.IsNullOrWhiteSpace(existingUrl) && string.Equals(existingKind, ProviderKinds.Gemini, StringComparison.OrdinalIgnoreCase)
                    ? GeminiEndpoint.DefaultBaseUrl
                    : existingUrl);
        var b = ProviderPresets.NormalizeUrlForCompare(
            string.IsNullOrWhiteSpace(newUrl) && string.Equals(newKind, ProviderKinds.Anthropic, StringComparison.OrdinalIgnoreCase)
                ? AnthropicEndpoint.DefaultBaseUrl
                : string.IsNullOrWhiteSpace(newUrl) && string.Equals(newKind, ProviderKinds.Gemini, StringComparison.OrdinalIgnoreCase)
                    ? GeminiEndpoint.DefaultBaseUrl
                    : newUrl);
        return string.Equals(a, b, StringComparison.Ordinal);
    }

    private static bool ValidBaseUrl(PutProvider cmd) =>
        (cmd.Kind is ProviderKinds.Anthropic or ProviderKinds.Gemini && string.IsNullOrWhiteSpace(cmd.BaseUrl))
        || ProviderRules.ValidBaseUrl(cmd.BaseUrl);

    private static bool MayBeKeyless(PutProvider cmd) =>
        cmd.Kind == ProviderKinds.OpenAiCompatible && LocalProviderDiscovery.IsAllowedLocalProviderUrl(cmd.BaseUrl);

    /// <summary>The key to save, or null to keep the current one.</summary>
    private static string? Key(PutProvider cmd) => string.IsNullOrWhiteSpace(cmd.ApiKey) ? null : cmd.ApiKey.Trim();
}
