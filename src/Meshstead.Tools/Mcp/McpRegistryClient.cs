using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meshstead.Connections;
using Meshstead.Mcp;

namespace Meshstead.Tools.Mcp;

public sealed record McpRegistryEnvVar(
    string Key,
    bool IsSecret,
    string? Description = null,
    bool IsRequired = false,
    string? DefaultValue = null);

public sealed record McpRegistryEntry(
    string Id,
    string Name,
    string Slug,
    string Description,
    string Transport,
    string? Url,
    string? Command,
    IReadOnlyList<string> Args,
    string AuthKind,
    string? AuthHeaderName,
    IReadOnlyList<string> EnvKeys,
    string? RepositoryUrl,
    string Source,
    IReadOnlyList<McpRegistryEnvVar>? EnvVars = null,
    string? WebsiteUrl = null,
    string? AuthHint = null);

public sealed record McpRegistrySearchResult(IReadOnlyList<McpRegistryEntry> Items, string? Warning = null);

/// <summary>Searches curated built-in entries plus the official MCP Registry over Meshstead's guarded transport.</summary>
public interface IMcpRegistryClient
{
    Task<McpRegistrySearchResult> SearchAsync(string? query, int limit, CancellationToken ct);
}

public sealed partial class McpRegistryClient(IConnectionTransport transport) : IMcpRegistryClient
{
    private const string RegistryBaseUrl = "https://registry.modelcontextprotocol.io/v0/servers";
    private const int MaxResponseBytes = 1_048_576;

    internal static readonly IReadOnlyList<McpRegistryEntry> Curated =
    [
        new(
            Id: "curated:mslearn",
            Name: "Microsoft Learn",
            Slug: "mslearn",
            Description: "Official Microsoft, Azure, and .NET documentation search and code samples.",
            Transport: "http",
            Url: "https://learn.microsoft.com/api/mcp",
            Command: null,
            Args: [],
            AuthKind: "none",
            AuthHeaderName: null,
            EnvKeys: [],
            RepositoryUrl: "https://github.com/MicrosoftDocs/mcp",
            Source: "curated"),
        new(
            Id: "curated:context7",
            Name: "Context7 Docs",
            Slug: "context7",
            Description: "Up-to-date, version-specific library documentation and code snippets.",
            Transport: "http",
            Url: "https://mcp.context7.com/mcp",
            Command: null,
            Args: [],
            AuthKind: "bearer",
            AuthHeaderName: null,
            EnvKeys: [],
            RepositoryUrl: "https://github.com/upstash/context7",
            Source: "curated"),
        new(
            Id: "curated:playwright",
            Name: "Playwright Browser",
            Slug: "playwright",
            Description: "Headless Chromium browser automation running safely inside an isolated microVM sandbox.",
            Transport: "stdio",
            Url: null,
            Command: "npx",
            Args:
            [
                "-y",
                "@playwright/mcp@latest",
                "--headless",
                "--browser",
                "chromium",
                "--executable-path",
                "/usr/bin/chromium",
                "--no-sandbox",
                "--isolated",
            ],
            AuthKind: "none",
            AuthHeaderName: null,
            EnvKeys: [],
            RepositoryUrl: "https://github.com/microsoft/playwright-mcp",
            Source: "curated"),
        new(
            Id: "curated:everything",
            Name: "MCP Everything",
            Slug: "everything",
            Description: "Reference MCP demo server with sample read, write, and resource tools.",
            Transport: "stdio",
            Url: null,
            Command: "npx",
            Args: ["-y", "@modelcontextprotocol/server-everything"],
            AuthKind: "none",
            AuthHeaderName: null,
            EnvKeys: [],
            RepositoryUrl: "https://github.com/modelcontextprotocol/servers",
            Source: "curated"),
    ];

    public async Task<McpRegistrySearchResult> SearchAsync(string? query, int limit, CancellationToken ct)
    {
        var cappedLimit = Math.Clamp(limit, 1, 25);
        var trimmed = (query ?? "").Trim();

        var results = new List<McpRegistryEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in Curated)
        {
            if (trimmed.Length == 0 || Matches(item, trimmed))
            {
                if (results.Count < cappedLimit && seen.Add(DedupKey(item)))
                    results.Add(item);
            }
        }

        string? warning = null;
        try
        {
            var url = trimmed.Length == 0
                ? $"{RegistryBaseUrl}?version=latest&limit={cappedLimit}"
                : $"{RegistryBaseUrl}?version=latest&limit={cappedLimit}&search={Uri.EscapeDataString(trimmed)}";

            using var http = new HttpClient(transport.Create([]), disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(10),
            };
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.UserAgent.ParseAdd("Meshstead/1.0");

            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                warning = $"Live MCP Registry returned HTTP {(int)resp.StatusCode}; showing built-in catalog entries.";
            }
            else
            {
                var body = await ReadCappedStringAsync(resp.Content, MaxResponseBytes, ct);
                foreach (var parsed in ParseRegistryResponse(body))
                {
                    if (results.Count >= cappedLimit) break;
                    if (seen.Add(DedupKey(parsed)))
                        results.Add(parsed);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            warning = "Could not reach the online MCP Registry right now; showing built-in catalog entries.";
        }

        return new McpRegistrySearchResult(results, warning);
    }

    internal static IReadOnlyList<McpRegistryEntry> ParseRegistryResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("servers", out var serversEl) || serversEl.ValueKind != JsonValueKind.Array)
            return [];

        var items = new List<McpRegistryEntry>();
        foreach (var raw in serversEl.EnumerateArray())
        {
            if (TryParseServerEntry(raw) is { } entry)
                items.Add(entry);
        }
        return items;
    }

    private static McpRegistryEntry? TryParseServerEntry(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        if (item.TryGetProperty("_meta", out var meta)
            && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("io.modelcontextprotocol.registry/official", out var official)
            && official.ValueKind == JsonValueKind.Object
            && official.TryGetProperty("isLatest", out var isLatestProp)
            && isLatestProp.ValueKind == JsonValueKind.False)
            return null;

        var server = item.TryGetProperty("server", out var inner) && inner.ValueKind == JsonValueKind.Object
            ? inner
            : item;

        var rawId = Str(server, "name") ?? "";
        var title = Str(server, "title");
        var displayName = !string.IsNullOrWhiteSpace(title) ? title! : HumanizeRegistryId(rawId);
        if (string.IsNullOrWhiteSpace(displayName)) return null;

        var desc = TrimMax(Str(server, "description"), 240) ?? "";

        string? repoUrl = null;
        if (server.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object)
            repoUrl = ValidHttpUrl(Str(repo, "url"));
        var websiteUrl = ValidHttpUrl(Str(server, "websiteUrl"));

        var slug = DeriveSlug(string.IsNullOrWhiteSpace(title) ? rawId.Split('/').LastOrDefault() ?? displayName : title!);

        // Prefer static streamable-http remotes first.
        if (server.TryGetProperty("remotes", out var remotes) && remotes.ValueKind == JsonValueKind.Array)
        {
            var chosen = SelectBestRemote(remotes);
            if (chosen is not null)
            {
                return new McpRegistryEntry(
                    Id: string.IsNullOrWhiteSpace(rawId) ? $"reg:{slug}" : rawId,
                    Name: displayName,
                    Slug: slug,
                    Description: desc,
                    Transport: "http",
                    Url: chosen.Value.Url,
                    Command: null,
                    Args: [],
                    AuthKind: chosen.Value.AuthKind,
                    AuthHeaderName: chosen.Value.HeaderName,
                    EnvKeys: [],
                    RepositoryUrl: repoUrl,
                    Source: "registry",
                    WebsiteUrl: websiteUrl,
                    AuthHint: chosen.Value.AuthHint);
            }
        }

        // Fall back to stdio npm / pypi packages.
        if (server.TryGetProperty("packages", out var packages) && packages.ValueKind == JsonValueKind.Array)
        {
            var chosen = SelectBestPackage(packages);
            if (chosen is not null)
            {
                return new McpRegistryEntry(
                    Id: string.IsNullOrWhiteSpace(rawId) ? $"reg:{slug}" : rawId,
                    Name: displayName,
                    Slug: slug,
                    Description: desc,
                    Transport: "stdio",
                    Url: null,
                    Command: chosen.Value.Command,
                    Args: chosen.Value.Args,
                    AuthKind: "none",
                    AuthHeaderName: null,
                    EnvKeys: [.. chosen.Value.EnvVars.Select(e => e.Key)],
                    RepositoryUrl: repoUrl,
                    Source: "registry",
                    EnvVars: chosen.Value.EnvVars,
                    WebsiteUrl: websiteUrl);
            }
        }

        return null;
    }

    private static (string Url, string AuthKind, string? HeaderName, string? AuthHint)? SelectBestRemote(JsonElement remotes)
    {
        (string Url, string AuthKind, string? HeaderName, string? AuthHint)? fallback = null;
        foreach (var rem in remotes.EnumerateArray())
        {
            if (rem.ValueKind != JsonValueKind.Object) continue;
            var type = Str(rem, "type") ?? "";
            if (!type.Equals("streamable-http", StringComparison.OrdinalIgnoreCase)
                && !type.Equals("http", StringComparison.OrdinalIgnoreCase))
                continue;

            var url = Str(rem, "url");
            if (string.IsNullOrWhiteSpace(url) || !McpRules.TryNormalizeUrl(url, out _, out _))
                continue;

            var (authKind, headerName, authHint) = ParseRemoteAuth(rem);
            var tuple = (url, authKind, headerName, authHint);
            if (!url.Contains('{', StringComparison.Ordinal))
                return tuple;
            fallback ??= tuple;
        }
        return fallback;
    }

    private static (string AuthKind, string? HeaderName, string? AuthHint) ParseRemoteAuth(JsonElement remote)
    {
        if (!remote.TryGetProperty("headers", out var headers) || headers.ValueKind != JsonValueKind.Array)
            return ("none", null, null);

        foreach (var hdr in headers.EnumerateArray())
        {
            if (hdr.ValueKind != JsonValueKind.Object) continue;
            var name = Str(hdr, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var hint = TrimMax(Str(hdr, "description"), 200);
            if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                return ("bearer", null, hint);
            if (McpRules.TryValidateHeaderName(name, out var normalized, out _))
                return ("header", normalized, hint);
        }
        return ("none", null, null);
    }

    private static (string Command, IReadOnlyList<string> Args, IReadOnlyList<McpRegistryEnvVar> EnvVars)? SelectBestPackage(JsonElement packages)
    {
        (string Command, IReadOnlyList<string> Args, IReadOnlyList<McpRegistryEnvVar> EnvVars)? pypi = null;
        foreach (var pkg in packages.EnumerateArray())
        {
            if (pkg.ValueKind != JsonValueKind.Object) continue;
            var registryType = Str(pkg, "registryType") ?? Str(pkg, "registry_name") ?? "";
            var identifier = Str(pkg, "identifier") ?? Str(pkg, "name");
            if (string.IsNullOrWhiteSpace(identifier)) continue;

            if (pkg.TryGetProperty("transport", out var tr) && tr.ValueKind == JsonValueKind.Object)
            {
                var trType = Str(tr, "type");
                if (!string.IsNullOrWhiteSpace(trType) && !trType.Equals("stdio", StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            var envVars = ExtractEnvVars(pkg);
            if (registryType.Equals("npm", StringComparison.OrdinalIgnoreCase))
                return ("npx", ["-y", identifier], envVars);
            if (registryType.Equals("pypi", StringComparison.OrdinalIgnoreCase))
                pypi ??= ("uvx", [identifier], envVars);
        }
        return pypi;
    }

    private static IReadOnlyList<McpRegistryEnvVar> ExtractEnvVars(JsonElement pkg)
    {
        if (!pkg.TryGetProperty("environmentVariables", out var envArr) || envArr.ValueKind != JsonValueKind.Array)
            return [];
        var vars = new List<McpRegistryEnvVar>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in envArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = Str(item, "name");
            if (!McpRules.TryValidateEnvKey(name, out var clean, out _) || !seen.Add(clean))
                continue;
            var isSecret = item.TryGetProperty("isSecret", out var secProp)
                && secProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? secProp.GetBoolean()
                : McpRules.LooksLikeSecretEnvKey(clean);
            var description = TrimMax(Str(item, "description"), 200);
            var isRequired = item.TryGetProperty("isRequired", out var reqProp) && reqProp.ValueKind == JsonValueKind.True;
            var defaultValue = TrimMax(Str(item, "default"), 200);
            vars.Add(new McpRegistryEnvVar(clean, isSecret, description, isRequired, defaultValue));
        }
        return vars;
    }

    private static string? TrimMax(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..(maxLen - 1)] + "…";
    }

    private static string? ValidHttpUrl(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) && McpRules.TryNormalizeUrl(raw, out _, out _)
            ? raw.Trim()
            : null;

    internal static string DeriveSlug(string raw)
    {
        var clean = NonSlugChars().Replace(raw.Trim().ToLowerInvariant(), "_").Trim('_');
        if (string.IsNullOrEmpty(clean)) return "mcp_server";
        if (char.IsAsciiDigit(clean[0])) clean = "s_" + clean;
        if (clean.Length < 2) clean += "_1";
        if (clean.Length > McpRules.MaxSlugLength) clean = clean[..McpRules.MaxSlugLength].TrimEnd('_');
        return clean.Length >= 2 ? clean : "mcp_server";
    }

    private static string HumanizeRegistryId(string id)
    {
        var tail = id.Split('/').LastOrDefault()?.Trim() ?? "";
        return string.IsNullOrEmpty(tail) ? id.Trim() : tail;
    }

    private static bool Matches(McpRegistryEntry item, string q) =>
        item.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
        || item.Slug.Contains(q, StringComparison.OrdinalIgnoreCase)
        || item.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
        || (item.Url?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
        || item.Args.Any(a => a.Contains(q, StringComparison.OrdinalIgnoreCase));

    private static string DedupKey(McpRegistryEntry e) =>
        e.Transport == "http" ? $"http:{e.Url}" : $"stdio:{e.Command}:{string.Join(' ', e.Args)}";

    private static string? Str(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : null;

    private static async Task<string> ReadCappedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buf = new byte[Math.Min(8192, maxBytes)];
        using var ms = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, maxBytes - (int)ms.Length + 1)), ct);
            if (read == 0) break;
            if (ms.Length + read > maxBytes)
                throw new McpClientException("MCP Registry response exceeded maximum size.");
            ms.Write(buf, 0, read);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonSlugChars();
}
