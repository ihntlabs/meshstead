using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Connections;
using Meshstead.Extensions;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Tools.Vetting;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// Secret-free request body for <c>POST /api/admin/mcp/vet</c>.
/// Intentionally accepts ZERO secret values — only declared <see cref="SecretEnvKeys"/> names and non-secret <see cref="PlainEnv"/>.
/// </summary>
public sealed record VetMcpServer(
    string? Name,
    string? Transport,
    string? Url,
    string? AuthKind,
    string? AuthHeaderName,
    string? Command,
    List<string>? Args,
    Dictionary<string, string>? PlainEnv,
    List<string>? SecretEnvKeys,
    string? Trust,
    bool DryRun = true);

internal static class VetMcpUrlHelper
{
    public static async Task<CapabilityFinding?> CheckAsync(
        Guid orgId,
        string slug,
        string rawUrl,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (!McpRules.TryNormalizeUrl(rawUrl, out var uri, out _))
            return null;

        if (!Origin.TryParse(uri.GetLeftPart(UriPartial.Authority), out var origin))
            return null;

        if (await destinations.FindAsync(new OrgId(orgId), origin.Host, origin.Port, ct) is { Addresses.Count: > 0 })
            return null;

        var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(uri.ToString(), resolver, floor, allowQuery: true, ct);
        if (urlErr is null)
            return null;

        var isMetadata = urlErr.Contains("metadata", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(origin.Host.Trim('[', ']'), out var ip) && IsLinkLocalMetadata(ip));

        return new CapabilityFinding(
            isMetadata ? FindingSeverity.Critical : FindingSeverity.Warning,
            CapabilitySignalKind.PrivateNetworkHost,
            $"mcp:{slug}",
            urlErr);
    }

    private static bool IsLinkLocalMetadata(IPAddress ip)
    {
        var addr = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = addr.GetAddressBytes();
            return b[0] == 169 && b[1] == 254;
        }
        return false;
    }
}

public static partial class VetMcpEndpoint
{
    public static ProblemDetails Validate(VetMcpServer command)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Name))
            return Refusals.BadRequest("Enter a display name for this MCP server.");

        var trimmedName = command.Name.Trim();
        if (trimmedName.Length > McpRules.MaxNameLength)
            return Refusals.BadRequest($"Name must be at most {McpRules.MaxNameLength} characters.");

        if (!McpRules.TryParseTransportKind(command.Transport, out var transport))
            return Refusals.BadRequest("Transport must be 'http' or 'stdio'.");

        if (command.Trust is not null && !McpRules.TryParseTrustLevel(command.Trust, out _))
            return Refusals.BadRequest("Trust must be 'trusted' or 'untrusted'.");

        if (!McpRules.TryParseAuthKind(command.AuthKind, out var authKind))
            return Refusals.BadRequest("AuthKind must be 'none', 'bearer', 'header', or 'oauth'.");

        if (transport == McpTransportKind.Stdio)
        {
            if (authKind == McpAuthKind.OAuth)
                return Refusals.BadRequest("OAuth 2.1 authentication is only supported for remote HTTP MCP servers.");
            if (!McpRules.TryValidateCommand(command.Command, out _, out var cmdErr))
                return Refusals.BadRequest(cmdErr!);
            if (!McpRules.TryValidateArgs(command.Args, out _, out var argsErr))
                return Refusals.BadRequest(argsErr!);
        }
        else
        {
            if (!McpRules.TryNormalizeUrl(command.Url, out _, out var urlError))
                return Refusals.BadRequest(urlError!);
            if (authKind == McpAuthKind.Header && !McpRules.TryValidateHeaderName(command.AuthHeaderName, out _, out var hdrError))
                return Refusals.BadRequest(hdrError!);
        }

        if (!TryValidateEnv(command.PlainEnv, command.SecretEnvKeys, out _, out _, out var envErr))
            return Refusals.BadRequest(envErr!);

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [NonTransactional]
    [WolverinePost("/api/admin/mcp/vet")]
    public static async Task<VettingReportView> Post(
        VetMcpServer command,
        [NotBody] Person caller,
        IExtensionVettingRunner runner,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        var trimmedName = command.Name!.Trim();
        McpRules.TryParseTransportKind(command.Transport, out var transport);
        McpRules.TryParseAuthKind(command.AuthKind, out var authKind);
        TryValidateEnv(command.PlainEnv, command.SecretEnvKeys, out var plainEnv, out var secretKeys, out _);

        var slug = DeriveSlug(trimmedName);
        string? normalizedUrl = null;
        string? headerName = null;
        string? validatedCommand = null;
        IReadOnlyList<string> validatedArgs = [];
        List<CapabilityFinding>? extraFindings = null;

        if (transport == McpTransportKind.Stdio)
        {
            McpRules.TryValidateCommand(command.Command, out validatedCommand, out _);
            McpRules.TryValidateArgs(command.Args, out var argsList, out _);
            validatedArgs = argsList ?? [];
        }
        else
        {
            McpRules.TryNormalizeUrl(command.Url, out var uri, out _);
            normalizedUrl = uri!.ToString();
            if (authKind == McpAuthKind.Header)
                McpRules.TryValidateHeaderName(command.AuthHeaderName, out headerName, out _);

            if (await VetMcpUrlHelper.CheckAsync(caller.OrgId, slug, normalizedUrl, destinations, resolver, floor, ct) is { } finding)
                extraFindings = [finding];
        }

        var spec = new McpServerVettingSpec(
            Slug: slug,
            Name: trimmedName,
            Transport: transport,
            Url: normalizedUrl,
            AuthKind: authKind,
            AuthHeaderName: headerName,
            Command: validatedCommand,
            Args: validatedArgs,
            PlainEnv: plainEnv,
            SecretEnvKeys: secretKeys,
            RequiresAuthSecret: authKind != McpAuthKind.None);

        var report = await runner.VetMcpServerAsync(spec, command.DryRun, extraFindings, ct);
        return VettingReportView.Of(report);
    }

    private static bool TryValidateEnv(
        IReadOnlyDictionary<string, string>? rawPlain,
        IReadOnlyList<string>? rawSecretKeys,
        out List<McpEnvPair> plain,
        out List<string> secretKeys,
        out string? error)
    {
        plain = [];
        secretKeys = [];
        error = null;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (rawPlain is not null)
        {
            if (rawPlain.Count > McpRules.MaxEnvVars)
            {
                error = $"At most {McpRules.MaxEnvVars} environment variables are allowed.";
                return false;
            }
            foreach (var (rawKey, rawVal) in rawPlain.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!McpRules.TryValidateEnvKey(rawKey, out var cleanKey, out var keyErr))
                {
                    error = keyErr;
                    return false;
                }
                if (rawVal is null || rawVal.Contains('\0', StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(rawVal) > McpRules.MaxEnvValueBytes)
                {
                    error = $"Environment variable \"{cleanKey}\" is invalid or exceeds {McpRules.MaxEnvValueBytes} bytes.";
                    return false;
                }
                if (!seen.Add(cleanKey))
                {
                    error = $"Duplicate environment variable \"{cleanKey}\".";
                    return false;
                }
                plain.Add(new McpEnvPair(cleanKey, rawVal));
            }
        }

        if (rawSecretKeys is not null)
        {
            foreach (var rawKey in rawSecretKeys)
            {
                if (!McpRules.TryValidateEnvKey(rawKey, out var cleanKey, out var keyErr))
                {
                    error = keyErr;
                    return false;
                }
                if (!seen.Add(cleanKey))
                {
                    error = $"Duplicate environment variable \"{cleanKey}\".";
                    return false;
                }
                secretKeys.Add(cleanKey);
            }
        }

        if (plain.Count + secretKeys.Count > McpRules.MaxEnvVars)
        {
            error = $"At most {McpRules.MaxEnvVars} environment variables are allowed.";
            return false;
        }

        return true;
    }

    private static string DeriveSlug(string name)
    {
        var candidate = NonSlugCharsRegex().Replace(name.ToLowerInvariant(), "_").Trim('_');
        if (candidate.Length > McpRules.MaxSlugLength)
            candidate = candidate[..McpRules.MaxSlugLength].TrimEnd('_');
        if (McpRules.TryNormalizeSlug(candidate, out var normalized, out _))
            return normalized;
        return "vet_preview";
    }

    [GeneratedRegex("[^a-z0-9_]+")]
    private static partial Regex NonSlugCharsRegex();
}
