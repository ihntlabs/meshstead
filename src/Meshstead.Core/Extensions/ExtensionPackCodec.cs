using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Meshstead.Mcp;
using Meshstead.Skills;

namespace Meshstead.Extensions;

/// <summary>One out-of-process MCP server declared inside a Portable Extension Pack.</summary>
public sealed record ParsedExtensionMcpServer(
    string Slug,
    string Name,
    McpTransportKind Transport,
    string? Url,
    McpAuthKind AuthKind,
    string? AuthHeaderName,
    string? OAuthScopes,
    string? Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> PlainEnv,
    IReadOnlyList<string> SecretEnvKeys,
    bool RequiresAuthSecret);

/// <summary>Normalized, validated representation of a Portable Extension Pack ready for preview or install.</summary>
public sealed record ParsedExtensionPack(
    string Slug,
    string Name,
    string PackVersion,
    string Description,
    string? Author,
    string? Homepage,
    string Category,
    IReadOnlyList<ParsedExtensionMcpServer> McpServers,
    IReadOnlyList<SkillPack> Skills,
    ExtensionCapabilities Capabilities,
    IReadOnlyList<string> Warnings);

/// <summary>Outcome of parsing a Portable Extension Pack (<c>.zip</c> or JSON manifest).</summary>
public sealed record ExtensionPackParseResult(bool Ok, ParsedExtensionPack? Pack, string? Error)
{
    public static ExtensionPackParseResult Success(ParsedExtensionPack pack) => new(true, pack, null);
    public static ExtensionPackParseResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// Parses Portable Extension Packs (<c>.zip</c> archives matching <c>plugin.json</c> / <c>.claude-plugin/plugin.json</c> +
/// <c>.mcp.json</c> / <c>mcp.json</c> + <c>skills/&lt;name&gt;/SKILL.md</c>, or standalone JSON manifests) and computes
/// pre-install capability disclosures without executing code or persisting state.
/// </summary>
public static class ExtensionPackCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const int MaxSingleTextEntryBytes = 512_000;

    /// <summary>Parses a <c>.zip</c> Portable Extension Pack stream with zip-slip and size-bomb guards.</summary>
    public static ExtensionPackParseResult ParseZip(Stream stream)
    {
        if (stream is null)
            return ExtensionPackParseResult.Fail("An extension pack zip archive is required.");

        ZipArchive archive;
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException)
        {
            return ExtensionPackParseResult.Fail("The uploaded file is not a valid zip archive.");
        }

        using (archive)
        {
            if (archive.Entries.Count > ExtensionPackRules.MaxZipEntries)
                return ExtensionPackParseResult.Fail($"The zip archive has too many entries (max {ExtensionPackRules.MaxZipEntries}).");

            var rawEntries = new List<(string Path, byte[] Bytes)>();
            long totalRead = 0;

            foreach (var entry in archive.Entries)
            {
                if (!TryValidateZipEntryPath(entry.FullName, out var isDirectory, out var pathError))
                    return ExtensionPackParseResult.Fail(pathError!);

                if (isDirectory)
                    continue;

                var normalizedPath = entry.FullName.Replace('\\', '/');
                if (IsIgnoredMetadataEntry(normalizedPath))
                    continue;

                var remaining = ExtensionPackRules.MaxZipUncompressedBytes - totalRead;
                if (remaining <= 0)
                    return ExtensionPackParseResult.Fail($"The zip archive exceeds the {ExtensionPackRules.MaxZipUncompressedBytes / (1024 * 1024)} MiB uncompressed limit.");

                var maxForEntry = Math.Min(remaining, MaxSingleTextEntryBytes);
                if (!TryReadBoundedBytes(entry, maxForEntry, out var bytes, out var readError))
                    return ExtensionPackParseResult.Fail(readError!);

                totalRead += bytes.Length;
                rawEntries.Add((normalizedPath, bytes));
            }

            if (rawEntries.Count == 0)
                return ExtensionPackParseResult.Fail("The zip archive is empty.");

            var files = StripCommonRootFolder(rawEntries);
            return ParseExtractedFiles(files);
        }
    }

    /// <summary>Parses a standalone JSON Portable Extension Pack manifest.</summary>
    public static ExtensionPackParseResult ParseManifestJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return ExtensionPackParseResult.Fail("Extension pack JSON manifest is required.");

        if (StrictUtf8.GetByteCount(json) > ExtensionPackRules.MaxManifestBytes)
            return ExtensionPackParseResult.Fail($"Extension pack manifest must be at most {ExtensionPackRules.MaxManifestBytes / 1024} KiB.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return ExtensionPackParseResult.Fail("Extension pack manifest is not valid JSON.");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return ExtensionPackParseResult.Fail("Extension pack manifest must be a JSON object.");

            var root = doc.RootElement;
            if (!TryReadMetadata(root, fallbackSlug: null, out var meta, out var metaErr))
                return ExtensionPackParseResult.Fail(metaErr!);

            var servers = new List<ParsedExtensionMcpServer>();
            if (root.TryGetProperty("mcpServers", out var mcpEl))
            {
                if (!TryParseMcpServersElement(mcpEl, servers, out var mcpErr))
                    return ExtensionPackParseResult.Fail(mcpErr!);
            }

            var skills = new List<SkillPack>();
            if (root.TryGetProperty("skills", out var skillsEl))
            {
                if (skillsEl.ValueKind != JsonValueKind.Array)
                    return ExtensionPackParseResult.Fail("\"skills\" must be a JSON array.");
                if (skillsEl.GetArrayLength() > ExtensionPackRules.MaxSkillsPerPack)
                    return ExtensionPackParseResult.Fail($"An extension pack can include at most {ExtensionPackRules.MaxSkillsPerPack} skills.");

                foreach (var item in skillsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        return ExtensionPackParseResult.Fail("Each skill entry must be a JSON object.");
                    if (!item.TryGetProperty("markdown", out var mdEl) || mdEl.ValueKind != JsonValueKind.String)
                        return ExtensionPackParseResult.Fail("Each skill entry must include a \"markdown\" string.");

                    var parsed = SkillPackCodec.ParseMarkdown(mdEl.GetString()!);
                    if (!parsed.Ok)
                        return ExtensionPackParseResult.Fail($"Invalid skill: {parsed.Error}");

                    List<SkillFile>? skillFiles = null;
                    if (item.TryGetProperty("files", out var filesEl) && filesEl.ValueKind != JsonValueKind.Null)
                    {
                        if (filesEl.ValueKind != JsonValueKind.Array)
                            return ExtensionPackParseResult.Fail("Skill \"files\" must be a JSON array.");
                        skillFiles = [];
                        foreach (var f in filesEl.EnumerateArray())
                        {
                            if (!f.TryGetProperty("path", out var pEl) || pEl.ValueKind != JsonValueKind.String
                                || !f.TryGetProperty("text", out var tEl) || tEl.ValueKind != JsonValueKind.String)
                                return ExtensionPackParseResult.Fail("Each skill file must include \"path\" and \"text\" strings.");
                            skillFiles.Add(new SkillFile(pEl.GetString()!, tEl.GetString()!));
                        }
                    }

                    var validatedFiles = SkillPackCodec.ValidateFiles(skillFiles);
                    if (!validatedFiles.Ok)
                        return ExtensionPackParseResult.Fail($"Invalid skill files: {validatedFiles.Error}");

                    var pack = parsed.Value! with { Files = validatedFiles.Value! };
                    if (skills.Any(s => string.Equals(s.Name, pack.Name, StringComparison.Ordinal)))
                        return ExtensionPackParseResult.Fail($"Duplicate skill \"{pack.Name}\" in extension pack.");
                    skills.Add(pack);
                }
            }

            if (servers.Count == 0 && skills.Count == 0)
                return ExtensionPackParseResult.Fail("Extension pack must contain at least one MCP server or one skill.");

            return ExtensionPackParseResult.Success(BuildParsedPack(meta, servers, skills));
        }
    }

    /// <summary>Builds capability disclosure and warnings for any <see cref="ParsedExtensionPack"/> (used by parser &amp; starter catalog).</summary>
    public static ParsedExtensionPack BuildParsedPack(
        (string Slug, string Name, string PackVersion, string Description, string? Author, string? Homepage, string Category) meta,
        IReadOnlyList<ParsedExtensionMcpServer> servers,
        IReadOnlyList<SkillPack> skills)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var secretKeys = new List<string>();
        var scriptPaths = new List<string>();
        var warnings = new List<string>();
        var hasStdio = false;

        foreach (var s in servers)
        {
            if (s.Transport == McpTransportKind.Stdio)
            {
                hasStdio = true;
                foreach (var k in s.SecretEnvKeys)
                    secretKeys.Add($"{s.Slug}:{k}");
            }
            else
            {
                if (Uri.TryCreate(s.Url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
                    hosts.Add(uri.Host);
                if (s.RequiresAuthSecret)
                    secretKeys.Add($"{s.Slug}:token");
            }
        }

        foreach (var sk in skills)
        {
            foreach (var f in sk.Files)
            {
                if (f.Path.StartsWith("scripts/", StringComparison.Ordinal))
                    scriptPaths.Add($"{sk.Name}/{f.Path}");
            }
            if (sk.Dropped.Count > 0)
                warnings.Add($"Skill \"{sk.Name}\" dropped unsupported frontmatter keys: {string.Join(", ", sk.Dropped)}.");
        }

        if (hasStdio)
            warnings.Add("Includes stdio MCP command(s) that execute inside the isolated Meshstead sandbox container/microVM, never on the host.");
        if (scriptPaths.Count > 0)
            warnings.Add($"Includes {scriptPaths.Count} bundled skill script(s) under scripts/ that agents may inspect or run inside the isolated sandbox.");

        var disclosure = CapabilityDisclosure.DiscloseComponents(meta.Name, meta.Description, meta.Author, servers, skills);
        if (disclosure.HasHiddenUnicode)
            warnings.Add("Detected hidden or invisible Unicode characters in skill instructions, references, or metadata.");
        if (disclosure.Findings.Any(f => f.Kind == CapabilitySignalKind.SuspiciousPlainEnv))
            warnings.Add("One or more stdio MCP plain environment variables can alter runtime loading, proxies, or upstream base URLs.");
        if (disclosure.Findings.Any(f => f.Kind == CapabilitySignalKind.InsecureHttpTransport))
            warnings.Add("One or more endpoints use unencrypted http:// transport.");

        var capabilities = new ExtensionCapabilities
        {
            HasStdioCommands = hasStdio,
            HasSkillScripts = scriptPaths.Count > 0,
            NetworkHosts = [.. hosts.Order(StringComparer.OrdinalIgnoreCase)],
            RequiredSecretKeys = secretKeys,
            ScriptPaths = [.. scriptPaths.Order(StringComparer.Ordinal)],
            RiskLevel = disclosure.RiskLevel,
            HasHiddenUnicode = disclosure.HasHiddenUnicode,
        };

        return new ParsedExtensionPack(
            meta.Slug,
            meta.Name,
            meta.PackVersion,
            meta.Description,
            meta.Author,
            meta.Homepage,
            meta.Category,
            servers,
            skills,
            capabilities,
            warnings);
    }

    private static ExtensionPackParseResult ParseExtractedFiles(IReadOnlyDictionary<string, byte[]> files)
    {
        (string Slug, string Name, string PackVersion, string Description, string? Author, string? Homepage, string Category)? meta = null;
        var servers = new List<ParsedExtensionMcpServer>();
        var seenServerSlugs = new HashSet<string>(StringComparer.Ordinal);

        string? pluginJsonPath = files.ContainsKey("plugin.json") ? "plugin.json"
            : files.ContainsKey(".claude-plugin/plugin.json") ? ".claude-plugin/plugin.json"
            : null;

        if (pluginJsonPath is not null)
        {
            if (!TryDecodeUtf8(files[pluginJsonPath], pluginJsonPath, out var pluginJson, out var utf8Err))
                return ExtensionPackParseResult.Fail(utf8Err!);

            try
            {
                using var doc = JsonDocument.Parse(pluginJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return ExtensionPackParseResult.Fail($"{pluginJsonPath} must be a JSON object.");

                if (!TryReadMetadata(doc.RootElement, fallbackSlug: null, out var parsedMeta, out var metaErr))
                    return ExtensionPackParseResult.Fail(metaErr!);
                meta = parsedMeta;

                if (doc.RootElement.TryGetProperty("mcpServers", out var inlineMcp))
                {
                    if (!TryParseMcpServersElement(inlineMcp, servers, out var mcpErr))
                        return ExtensionPackParseResult.Fail(mcpErr!);
                    foreach (var s in servers) seenServerSlugs.Add(s.Slug);
                }
            }
            catch (JsonException)
            {
                return ExtensionPackParseResult.Fail($"{pluginJsonPath} is not valid JSON.");
            }
        }

        string? mcpJsonPath = files.ContainsKey(".mcp.json") ? ".mcp.json"
            : files.ContainsKey("mcp.json") ? "mcp.json"
            : null;

        if (mcpJsonPath is not null)
        {
            if (!TryDecodeUtf8(files[mcpJsonPath], mcpJsonPath, out var mcpJson, out var utf8Err))
                return ExtensionPackParseResult.Fail(utf8Err!);

            try
            {
                using var doc = JsonDocument.Parse(mcpJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return ExtensionPackParseResult.Fail($"{mcpJsonPath} must be a JSON object.");

                var mcpEl = doc.RootElement.TryGetProperty("mcpServers", out var nested) ? nested : doc.RootElement;
                var fileServers = new List<ParsedExtensionMcpServer>();
                if (!TryParseMcpServersElement(mcpEl, fileServers, out var mcpErr))
                    return ExtensionPackParseResult.Fail(mcpErr!);

                foreach (var s in fileServers)
                {
                    if (!seenServerSlugs.Add(s.Slug))
                        return ExtensionPackParseResult.Fail($"Duplicate MCP server slug \"{s.Slug}\" across manifests.");
                    servers.Add(s);
                }
            }
            catch (JsonException)
            {
                return ExtensionPackParseResult.Fail($"{mcpJsonPath} is not valid JSON.");
            }
        }

        if (servers.Count > ExtensionPackRules.MaxMcpServersPerPack)
            return ExtensionPackParseResult.Fail($"An extension pack can include at most {ExtensionPackRules.MaxMcpServersPerPack} MCP servers.");

        // Parse skills under skills/<folder>/SKILL.md (or root SKILL.md if a single-skill pack).
        var skills = new List<SkillPack>();
        var skillMdPaths = files.Keys
            .Where(p => string.Equals(p, "SKILL.md", StringComparison.Ordinal)
                || (p.StartsWith("skills/", StringComparison.Ordinal)
                    && p.EndsWith("/SKILL.md", StringComparison.Ordinal)
                    && p.Count(c => c == '/') == 2))
            .Order(StringComparer.Ordinal)
            .ToList();

        if (skillMdPaths.Count > ExtensionPackRules.MaxSkillsPerPack)
            return ExtensionPackParseResult.Fail($"An extension pack can include at most {ExtensionPackRules.MaxSkillsPerPack} skills.");

        foreach (var skillMdPath in skillMdPaths)
        {
            var parsed = SkillPackCodec.ParseMarkdown(files[skillMdPath]);
            if (!parsed.Ok)
                return ExtensionPackParseResult.Fail($"Invalid skill at {skillMdPath}: {parsed.Error}");

            var folderPrefix = skillMdPath == "SKILL.md"
                ? ""
                : skillMdPath[..^"SKILL.md".Length];

            var rawSkillFiles = new List<SkillFile>();
            foreach (var kv in files.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (kv.Key == skillMdPath) continue;
                if (folderPrefix.Length > 0 && !kv.Key.StartsWith(folderPrefix, StringComparison.Ordinal)) continue;
                if (folderPrefix.Length == 0 && (kv.Key.StartsWith("skills/", StringComparison.Ordinal) || kv.Key is "plugin.json" or ".claude-plugin/plugin.json" or "mcp.json" or ".mcp.json"))
                    continue;

                var relPath = kv.Key[folderPrefix.Length..];
                if (SkillStore.PathRefusal(relPath) is not null)
                    continue;

                if (!TryDecodeUtf8(kv.Value, kv.Key, out var text, out var textErr))
                    return ExtensionPackParseResult.Fail(textErr!);
                rawSkillFiles.Add(new SkillFile(relPath, text));
            }

            var validatedFiles = SkillPackCodec.ValidateFiles(rawSkillFiles);
            if (!validatedFiles.Ok)
                return ExtensionPackParseResult.Fail($"Invalid skill files under {skillMdPath}: {validatedFiles.Error}");

            var skillPack = parsed.Value! with { Files = validatedFiles.Value! };
            if (skills.Any(s => string.Equals(s.Name, skillPack.Name, StringComparison.Ordinal)))
                return ExtensionPackParseResult.Fail($"Duplicate skill \"{skillPack.Name}\" in extension pack.");
            skills.Add(skillPack);
        }

        if (servers.Count == 0 && skills.Count == 0)
            return ExtensionPackParseResult.Fail("Extension pack archive must contain at least one MCP server (.mcp.json) or one skill (skills/<name>/SKILL.md).");

        if (meta is null)
        {
            var fallbackName = skills.FirstOrDefault()?.Name ?? servers.First().Name;
            var fallbackDesc = skills.FirstOrDefault()?.Description ?? $"Portable extension pack for {fallbackName}.";
            if (!ExtensionPackRules.TryDeriveSlug(null, fallbackName, out var derivedSlug, out var slugErr))
                return ExtensionPackParseResult.Fail(slugErr!);
            meta = (derivedSlug, fallbackName, "1.0.0", fallbackDesc, null, null, "Extension");
        }

        return ExtensionPackParseResult.Success(BuildParsedPack(meta.Value, servers, skills));
    }

    private static bool TryReadMetadata(
        JsonElement root,
        string? fallbackSlug,
        out (string Slug, string Name, string PackVersion, string Description, string? Author, string? Homepage, string Category) meta,
        out string? error)
    {
        meta = default;
        error = null;

        var rawId = ReadOptionalString(root, "id") ?? ReadOptionalString(root, "slug") ?? fallbackSlug;
        var rawName = ReadOptionalString(root, "name");
        if (string.IsNullOrWhiteSpace(rawName) && string.IsNullOrWhiteSpace(rawId))
        {
            error = "Extension pack manifest must include \"name\" or \"id\".";
            return false;
        }

        var name = string.IsNullOrWhiteSpace(rawName) ? rawId!.Trim() : rawName.Trim();
        if (name.Length > ExtensionPackRules.MaxNameLength)
        {
            error = $"Extension pack name must be at most {ExtensionPackRules.MaxNameLength} characters.";
            return false;
        }

        if (!ExtensionPackRules.TryDeriveSlug(rawId, name, out var slug, out error))
            return false;

        var version = (ReadOptionalString(root, "version") ?? "1.0.0").Trim();
        if (version.Length == 0) version = "1.0.0";
        if (version.Length > ExtensionPackRules.MaxVersionLength)
        {
            error = $"Extension pack version must be at most {ExtensionPackRules.MaxVersionLength} characters.";
            return false;
        }

        var description = (ReadOptionalString(root, "description") ?? $"Portable extension pack for {name}.").Trim();
        if (description.Length > ExtensionPackRules.MaxDescriptionLength)
        {
            error = $"Extension pack description must be at most {ExtensionPackRules.MaxDescriptionLength} characters.";
            return false;
        }

        string? author = null;
        if (root.TryGetProperty("author", out var authorEl))
        {
            if (authorEl.ValueKind == JsonValueKind.String)
                author = authorEl.GetString()?.Trim();
            else if (authorEl.ValueKind == JsonValueKind.Object)
                author = ReadOptionalString(authorEl, "name")?.Trim();
            if (author is { Length: > ExtensionPackRules.MaxAuthorLength })
                author = author[..ExtensionPackRules.MaxAuthorLength];
            if (string.IsNullOrWhiteSpace(author)) author = null;
        }

        var rawHomepage = ReadOptionalString(root, "homepage") ?? ReadOptionalString(root, "repository");
        if (!ExtensionPackRules.TryNormalizeHomepage(rawHomepage, out var homepage, out error))
            return false;

        var category = (ReadOptionalString(root, "category") ?? "Extension").Trim();
        if (string.IsNullOrWhiteSpace(category)) category = "Extension";
        if (category.Length > ExtensionPackRules.MaxCategoryLength)
            category = category[..ExtensionPackRules.MaxCategoryLength];

        meta = (slug, name, version, description, author, homepage, category);
        return true;
    }

    private static bool TryParseMcpServersElement(
        JsonElement mcpEl,
        List<ParsedExtensionMcpServer> target,
        out string? error)
    {
        error = null;
        if (mcpEl.ValueKind != JsonValueKind.Object)
        {
            error = "\"mcpServers\" must be a JSON object keyed by server slug.";
            return false;
        }

        foreach (var prop in mcpEl.EnumerateObject())
        {
            if (target.Count >= ExtensionPackRules.MaxMcpServersPerPack)
            {
                error = $"An extension pack can include at most {ExtensionPackRules.MaxMcpServersPerPack} MCP servers.";
                return false;
            }
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                error = $"MCP server \"{prop.Name}\" must be a JSON object.";
                return false;
            }
            if (!McpRules.TryNormalizeSlug(prop.Name, out var slug, out error))
                return false;
            if (target.Any(s => string.Equals(s.Slug, slug, StringComparison.Ordinal)))
            {
                error = $"Duplicate MCP server slug \"{slug}\".";
                return false;
            }

            var entry = prop.Value;
            var displayName = (ReadOptionalString(entry, "name") ?? prop.Name).Trim();
            if (displayName.Length > McpRules.MaxNameLength)
                displayName = displayName[..McpRules.MaxNameLength];

            var rawUrl = ReadOptionalString(entry, "url");
            var rawCommand = ReadOptionalString(entry, "command");

            if (!string.IsNullOrWhiteSpace(rawUrl) && !string.IsNullOrWhiteSpace(rawCommand))
            {
                error = $"MCP server \"{slug}\" cannot specify both \"url\" and \"command\".";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(rawUrl))
            {
                if (!McpRules.TryNormalizeUrl(rawUrl, out var uri, out error))
                    return false;

                var (authKind, authHeaderName, oauthScopes, requiresSecret, authErr) = ParseHttpAuth(entry);
                if (authErr is not null)
                {
                    error = $"MCP server \"{slug}\": {authErr}";
                    return false;
                }

                target.Add(new ParsedExtensionMcpServer(
                    slug,
                    displayName,
                    McpTransportKind.Http,
                    uri.ToString(),
                    authKind,
                    authHeaderName,
                    oauthScopes,
                    Command: null,
                    Args: [],
                    PlainEnv: new Dictionary<string, string>(StringComparer.Ordinal),
                    SecretEnvKeys: [],
                    RequiresAuthSecret: requiresSecret));
            }
            else if (!string.IsNullOrWhiteSpace(rawCommand))
            {
                if (!McpRules.TryValidateCommand(rawCommand, out var command, out error))
                    return false;

                var rawArgs = new List<string>();
                if (entry.TryGetProperty("args", out var argsEl) && argsEl.ValueKind != JsonValueKind.Null)
                {
                    if (argsEl.ValueKind != JsonValueKind.Array)
                    {
                        error = $"MCP server \"{slug}\": \"args\" must be an array of strings.";
                        return false;
                    }
                    foreach (var a in argsEl.EnumerateArray())
                    {
                        if (a.ValueKind != JsonValueKind.String)
                        {
                            error = $"MCP server \"{slug}\": every argument must be a string.";
                            return false;
                        }
                        rawArgs.Add(a.GetString()!);
                    }
                }
                if (!McpRules.TryValidateArgs(rawArgs, out var args, out error))
                    return false;

                var plainEnv = new Dictionary<string, string>(StringComparer.Ordinal);
                var secretEnvKeys = new List<string>();
                if (entry.TryGetProperty("env", out var envEl) && envEl.ValueKind != JsonValueKind.Null)
                {
                    if (envEl.ValueKind != JsonValueKind.Object)
                    {
                        error = $"MCP server \"{slug}\": \"env\" must be an object.";
                        return false;
                    }
                    foreach (var envProp in envEl.EnumerateObject())
                    {
                        if (!McpRules.TryValidateEnvKey(envProp.Name, out var envKey, out error))
                            return false;
                        var val = envProp.Value.ValueKind == JsonValueKind.String ? envProp.Value.GetString() ?? "" : envProp.Value.ToString();
                        if (IsSecretPlaceholder(val))
                            secretEnvKeys.Add(envKey);
                        else
                            plainEnv[envKey] = val;
                    }
                    if (plainEnv.Count + secretEnvKeys.Count > McpRules.MaxEnvVars)
                    {
                        error = $"MCP server \"{slug}\": at most {McpRules.MaxEnvVars} environment variables are allowed.";
                        return false;
                    }
                }

                target.Add(new ParsedExtensionMcpServer(
                    slug,
                    displayName,
                    McpTransportKind.Stdio,
                    Url: null,
                    AuthKind: McpAuthKind.None,
                    AuthHeaderName: null,
                    OAuthScopes: null,
                    Command: command,
                    Args: args,
                    PlainEnv: plainEnv,
                    SecretEnvKeys: secretEnvKeys,
                    RequiresAuthSecret: false));
            }
            else
            {
                error = $"MCP server \"{slug}\" must specify either \"url\" (http) or \"command\" (stdio).";
                return false;
            }
        }

        return true;
    }

    private static (McpAuthKind AuthKind, string? HeaderName, string? OAuthScopes, bool RequiresSecret, string? Error) ParseHttpAuth(JsonElement entry)
    {
        var rawAuth = ReadOptionalString(entry, "authKind") ?? ReadOptionalString(entry, "auth");
        var oauthScopes = entry.TryGetProperty("oauth", out var oauthEl) && oauthEl.ValueKind == JsonValueKind.Object
            ? ReadOptionalString(oauthEl, "scopes")
            : ReadOptionalString(entry, "oauthScopes");

        if (!string.IsNullOrWhiteSpace(rawAuth))
        {
            if (!McpRules.TryParseAuthKind(rawAuth, out var parsed))
                return (default, null, null, false, "authKind must be 'none', 'bearer', 'header', or 'oauth'.");

            if (parsed == McpAuthKind.Header)
            {
                var hdr = ReadOptionalString(entry, "authHeaderName");
                if (!McpRules.TryValidateHeaderName(hdr, out var validHdr, out var hdrErr))
                    return (default, null, null, false, hdrErr);
                return (McpAuthKind.Header, validHdr, null, true, null);
            }

            return (parsed, null, parsed == McpAuthKind.OAuth ? oauthScopes : null, parsed == McpAuthKind.Bearer, null);
        }

        if (entry.TryGetProperty("headers", out var headersEl) && headersEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var h in headersEl.EnumerateObject())
            {
                var val = h.Value.ValueKind == JsonValueKind.String ? h.Value.GetString() ?? "" : "";
                if (string.Equals(h.Name, "Authorization", StringComparison.OrdinalIgnoreCase)
                    && val.TrimStart().StartsWith("Bearer", StringComparison.OrdinalIgnoreCase))
                {
                    return (McpAuthKind.Bearer, null, null, true, null);
                }
                if (!McpRules.TryValidateHeaderName(h.Name, out var validHdr, out var hdrErr))
                    return (default, null, null, false, hdrErr);
                return (McpAuthKind.Header, validHdr, null, true, null);
            }
        }

        return (McpAuthKind.None, null, null, false, null);
    }

    private static bool IsSecretPlaceholder(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length == 0
            || (trimmed.StartsWith("${", StringComparison.Ordinal) && trimmed.EndsWith('}'))
            || (trimmed.StartsWith('<') && trimmed.EndsWith('>'));
    }

    private static string? ReadOptionalString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool TryDecodeUtf8(byte[] bytes, string path, out string text, out string? error)
    {
        try
        {
            text = StrictUtf8.GetString(bytes);
            if (text.Contains('\0'))
            {
                error = $"{path} must be plain text without NUL bytes.";
                text = "";
                return false;
            }
            if (text.StartsWith('\uFEFF')) text = text[1..];
            error = null;
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            error = $"{path} must be valid UTF-8 text.";
            return false;
        }
    }

    private static bool IsIgnoredMetadataEntry(string path) =>
        path.StartsWith("__MACOSX/", StringComparison.Ordinal)
        || path.EndsWith("/.DS_Store", StringComparison.Ordinal)
        || string.Equals(path, ".DS_Store", StringComparison.Ordinal);

    private static Dictionary<string, byte[]> StripCommonRootFolder(List<(string Path, byte[] Bytes)> entries)
    {
        string? commonRoot = null;
        var allNested = true;
        foreach (var (path, _) in entries)
        {
            var slash = path.IndexOf('/');
            if (slash <= 0)
            {
                allNested = false;
                break;
            }
            var root = path[..(slash + 1)];
            if (commonRoot is null) commonRoot = root;
            else if (!string.Equals(commonRoot, root, StringComparison.Ordinal))
            {
                allNested = false;
                break;
            }
        }

        var dict = new Dictionary<string, byte[]>(entries.Count, StringComparer.Ordinal);
        foreach (var (path, bytes) in entries)
        {
            var stripped = allNested && commonRoot is not null ? path[commonRoot.Length..] : path;
            if (stripped.Length > 0)
                dict[stripped] = bytes;
        }
        return dict;
    }

    private static bool TryValidateZipEntryPath(string fullName, out bool isDirectory, out string? error)
    {
        isDirectory = false;
        error = null;
        if (string.IsNullOrEmpty(fullName) || fullName.Contains('\0') || fullName.Contains('\\'))
        {
            error = "The zip archive contains an invalid entry path.";
            return false;
        }
        if (fullName.StartsWith('/'))
        {
            error = "The zip archive cannot contain absolute paths.";
            return false;
        }
        if (fullName.EndsWith('/'))
        {
            isDirectory = true;
            return true;
        }
        foreach (var seg in fullName.Split('/'))
        {
            if (seg.Length == 0 || seg is "." or "..")
            {
                error = $"The zip archive contains an unsafe entry path '{fullName}'.";
                return false;
            }
        }
        return true;
    }

    private static bool TryReadBoundedBytes(ZipArchiveEntry entry, long maxBytes, out byte[] bytes, out string? error)
    {
        bytes = [];
        error = null;
        if (entry.Length > maxBytes)
        {
            error = $"Zip entry '{entry.FullName}' exceeds the maximum allowed size ({maxBytes / 1024} KiB).";
            return false;
        }
        using var entryStream = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        long total = 0;
        int read;
        while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                error = $"Zip entry '{entry.FullName}' exceeds the maximum allowed size ({maxBytes / 1024} KiB).";
                return false;
            }
            ms.Write(buffer, 0, read);
        }
        bytes = ms.ToArray();
        return true;
    }
}
