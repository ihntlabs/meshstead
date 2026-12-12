using System.IO.Compression;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace Meshstead.Skills;

/// <summary>A parsed <c>agentskills.io</c> skill pack ready for import, or a skill ready for export.</summary>
public sealed record SkillPack(
    string Name,
    string Description,
    string Body,
    IReadOnlyList<SkillFile> Files,
    IReadOnlyList<string> Dropped);

/// <summary>Outcome of parsing a skill pack (<c>SKILL.md</c> or <c>.zip</c>).</summary>
public sealed record SkillPackResult<T>(bool Ok, T? Value, string? Error)
{
    public static SkillPackResult<T> Success(T value) => new(true, value, null);
    public static SkillPackResult<T> Fail(string error) => new(false, default, error);
}

/// <summary>
/// Parses and serializes <c>agentskills.io</c> <c>SKILL.md</c> documents (YAML frontmatter + Markdown body)
/// and multi-file <c>.zip</c> packs (<c>&lt;slug&gt;/SKILL.md</c> + resource files under <c>references/</c>, <c>scripts/</c>, <c>templates/</c>),
/// enforcing <see cref="SkillLimits"/>, strict UTF-8, and zip-slip path traversal protection.
/// </summary>
public static class SkillPackCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly ISerializer YamlSerializer = new SerializerBuilder().Build();

    /// <summary>Maximum allowed byte length of a <c>SKILL.md</c> file (frontmatter + body).</summary>
    public const int MaxMarkdownBytes = SkillLimits.MaxBodyBytes + 8192;

    /// <summary>Maximum number of zip entries inspected before rejecting a malformed or bomb archive.</summary>
    private const int MaxZipEntries = SkillLimits.MaxFiles + 32;

    /// <summary>Maximum total uncompressed bytes read from a zip archive.</summary>
    private const int MaxZipUncompressedBytes = MaxMarkdownBytes + SkillLimits.MaxFilesBytes;

    /// <summary>Parses UTF-8 <c>SKILL.md</c> bytes.</summary>
    public static SkillPackResult<SkillPack> ParseMarkdown(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.Length > MaxMarkdownBytes)
            return SkillPackResult<SkillPack>.Fail(SkillCopy.BodyTooLong);

        string text;
        try
        {
            text = StrictUtf8.GetString(utf8Bytes);
        }
        catch (DecoderFallbackException)
        {
            return SkillPackResult<SkillPack>.Fail("SKILL.md must be valid UTF-8 text.");
        }

        return ParseMarkdown(text);
    }

    /// <summary>Parses a <c>SKILL.md</c> string (YAML frontmatter delimited by <c>---</c> + Markdown body).</summary>
    public static SkillPackResult<SkillPack> ParseMarkdown(string markdown)
    {
        if (markdown is null)
            return SkillPackResult<SkillPack>.Fail("SKILL.md content is required.");

        if (markdown.Contains('\0'))
            return SkillPackResult<SkillPack>.Fail(SkillCopy.FileIsText);

        if (StrictUtf8.GetByteCount(markdown) > MaxMarkdownBytes)
            return SkillPackResult<SkillPack>.Fail(SkillCopy.BodyTooLong);

        if (markdown.StartsWith('\uFEFF'))
            markdown = markdown[1..];

        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!TrySplitFrontmatter(normalized, out var yamlText, out var body))
            return SkillPackResult<SkillPack>.Fail("SKILL.md must start with YAML frontmatter delimited by '---'.");

        if (!TryParseFrontmatter(yamlText, out var name, out var description, out var dropped, out var fmError))
            return SkillPackResult<SkillPack>.Fail(fmError!);

        if (SkillStore.NameRefusal(name!) is { } nameErr)
            return SkillPackResult<SkillPack>.Fail(nameErr);

        if (SkillStore.DescriptionRefusal(description!) is { } descErr)
            return SkillPackResult<SkillPack>.Fail(descErr);

        var trimmedBody = body.TrimStart('\n');
        if (string.IsNullOrWhiteSpace(trimmedBody))
            return SkillPackResult<SkillPack>.Fail("SKILL.md body cannot be empty.");

        if (StrictUtf8.GetByteCount(trimmedBody) > SkillLimits.MaxBodyBytes)
            return SkillPackResult<SkillPack>.Fail(SkillCopy.BodyTooLong);

        return SkillPackResult<SkillPack>.Success(new SkillPack(name!, description!.Trim(), trimmedBody, [], dropped));
    }

    /// <summary>Validates structured fields (name, description, body, optional files) into a <see cref="SkillPack"/>.</summary>
    public static SkillPackResult<SkillPack> BuildPack(
        string? name,
        string? description,
        string? body,
        IReadOnlyList<SkillFile>? files)
    {
        var trimmedName = name?.Trim() ?? "";
        if (SkillStore.NameRefusal(trimmedName) is { } nameErr)
            return SkillPackResult<SkillPack>.Fail(nameErr);

        var trimmedDesc = description?.Trim() ?? "";
        if (SkillStore.DescriptionRefusal(trimmedDesc) is { } descErr)
            return SkillPackResult<SkillPack>.Fail(descErr);

        if (body is null)
            return SkillPackResult<SkillPack>.Fail("Skill instructions cannot be empty.");

        if (body.Contains('\0'))
            return SkillPackResult<SkillPack>.Fail(SkillCopy.FileIsText);

        var normalizedBody = body.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\n');
        if (string.IsNullOrWhiteSpace(normalizedBody))
            return SkillPackResult<SkillPack>.Fail("Skill instructions cannot be empty.");

        if (StrictUtf8.GetByteCount(normalizedBody) > SkillLimits.MaxBodyBytes)
            return SkillPackResult<SkillPack>.Fail(SkillCopy.BodyTooLong);

        var filesResult = ValidateFiles(files);
        if (!filesResult.Ok)
            return SkillPackResult<SkillPack>.Fail(filesResult.Error!);

        return SkillPackResult<SkillPack>.Success(new SkillPack(trimmedName, trimmedDesc, normalizedBody, filesResult.Value!, []));
    }

    /// <summary>Serializes a skill to standard <c>agentskills.io</c> <c>SKILL.md</c> format.</summary>
    public static string SerializeMarkdown(string name, string description, string body)
    {
        var frontmatter = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["name"] = name,
            ["description"] = description,
        };
        var yaml = YamlSerializer.Serialize(frontmatter).TrimEnd('\r', '\n');
        var cleanBody = body.TrimStart('\r', '\n');
        return $"---\n{yaml}\n---\n\n{cleanBody}";
    }

    /// <summary>Validates and normalizes a list of <see cref="SkillFile"/>s against <see cref="SkillLimits"/>.</summary>
    public static SkillPackResult<IReadOnlyList<SkillFile>> ValidateFiles(IReadOnlyList<SkillFile>? files)
    {
        if (files is null || files.Count == 0)
            return SkillPackResult<IReadOnlyList<SkillFile>>.Success([]);

        if (files.Count > SkillLimits.MaxFiles)
            return SkillPackResult<IReadOnlyList<SkillFile>>.Fail(SkillCopy.TooManyFiles);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;
        var result = new List<SkillFile>(files.Count);

        foreach (var file in files)
        {
            if (file is null || string.IsNullOrEmpty(file.Path) || file.Text is null)
                return SkillPackResult<IReadOnlyList<SkillFile>>.Fail(SkillCopy.PathRule);

            if (SkillStore.PathRefusal(file.Path) is { } pathErr)
                return SkillPackResult<IReadOnlyList<SkillFile>>.Fail(pathErr);

            if (!seen.Add(file.Path))
                return SkillPackResult<IReadOnlyList<SkillFile>>.Fail($"Duplicate file path '{file.Path}'.");

            if (file.Text.Contains('\0'))
                return SkillPackResult<IReadOnlyList<SkillFile>>.Fail(SkillCopy.FileIsText);

            totalBytes += StrictUtf8.GetByteCount(file.Text);
            if (totalBytes > SkillLimits.MaxFilesBytes)
                return SkillPackResult<IReadOnlyList<SkillFile>>.Fail(SkillCopy.FilesTooLarge);

            result.Add(new SkillFile(file.Path, file.Text));
        }

        return SkillPackResult<IReadOnlyList<SkillFile>>.Success(result);
    }

    /// <summary>
    /// Parses a <c>.zip</c> skill pack containing <c>&lt;slug&gt;/SKILL.md</c> (or root <c>SKILL.md</c>)
    /// and optional resource files under <c>references/</c>, <c>scripts/</c>, or <c>templates/</c>.
    /// </summary>
    public static SkillPackResult<SkillPack> ParseZip(Stream stream)
    {
        if (stream is null)
            return SkillPackResult<SkillPack>.Fail("A zip archive is required.");

        ZipArchive archive;
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException)
        {
            return SkillPackResult<SkillPack>.Fail("The uploaded file is not a valid zip archive.");
        }

        using (archive)
        {
            if (archive.Entries.Count > MaxZipEntries)
                return SkillPackResult<SkillPack>.Fail($"The zip archive has too many entries (max {MaxZipEntries}).");

            var rawEntries = new List<(string Path, byte[] Bytes)>();
            long totalRead = 0;

            foreach (var entry in archive.Entries)
            {
                if (!TryValidateZipEntryPath(entry.FullName, out var isDirectory, out var pathError))
                    return SkillPackResult<SkillPack>.Fail(pathError!);

                if (isDirectory)
                    continue;

                var remaining = MaxZipUncompressedBytes - totalRead;
                if (remaining <= 0)
                    return SkillPackResult<SkillPack>.Fail(SkillCopy.FilesTooLarge);

                var maxForEntry = Math.Min(remaining, Math.Max(MaxMarkdownBytes, SkillLimits.MaxFilesBytes));
                if (!TryReadBoundedBytes(entry, maxForEntry, out var bytes, out var readError))
                    return SkillPackResult<SkillPack>.Fail(readError!);

                totalRead += bytes.Length;
                rawEntries.Add((entry.FullName, bytes));
            }

            if (rawEntries.Count == 0)
                return SkillPackResult<SkillPack>.Fail("The zip archive is empty.");

            // Locate SKILL.md: either at root ("SKILL.md") or inside a single top-level folder ("<slug>/SKILL.md").
            var skillMdEntries = rawEntries
                .Where(e => string.Equals(e.Path, "SKILL.md", StringComparison.Ordinal)
                    || (e.Path.Count(c => c == '/') == 1 && e.Path.EndsWith("/SKILL.md", StringComparison.Ordinal)))
                .ToList();

            if (skillMdEntries.Count == 0)
                return SkillPackResult<SkillPack>.Fail("The zip archive must contain SKILL.md (or <slug>/SKILL.md).");

            if (skillMdEntries.Count > 1)
                return SkillPackResult<SkillPack>.Fail("The zip archive contains multiple SKILL.md files.");

            var skillMdEntry = skillMdEntries[0];
            var slash = skillMdEntry.Path.IndexOf('/');
            var prefix = slash >= 0 ? skillMdEntry.Path[..(slash + 1)] : "";

            var mdResult = ParseMarkdown(skillMdEntry.Bytes);
            if (!mdResult.Ok)
                return mdResult;

            var files = new List<SkillFile>();
            foreach (var (entryPath, bytes) in rawEntries)
            {
                if (string.Equals(entryPath, skillMdEntry.Path, StringComparison.Ordinal))
                    continue;

                string relPath;
                if (prefix.Length > 0)
                {
                    if (!entryPath.StartsWith(prefix, StringComparison.Ordinal))
                        return SkillPackResult<SkillPack>.Fail($"Unexpected entry outside '{prefix}': '{entryPath}'.");
                    relPath = entryPath[prefix.Length..];
                }
                else
                {
                    relPath = entryPath;
                }

                string text;
                try
                {
                    text = StrictUtf8.GetString(bytes);
                }
                catch (DecoderFallbackException)
                {
                    return SkillPackResult<SkillPack>.Fail($"File '{relPath}' must be valid UTF-8 text.");
                }

                files.Add(new SkillFile(relPath, text));
            }

            var filesResult = ValidateFiles(files);
            if (!filesResult.Ok)
                return SkillPackResult<SkillPack>.Fail(filesResult.Error!);

            var pack = mdResult.Value!;
            return SkillPackResult<SkillPack>.Success(pack with { Files = filesResult.Value! });
        }
    }

    /// <summary>Serializes a skill and its resource files into a <c>.zip</c> archive under <c>&lt;name&gt;/</c>.</summary>
    public static byte[] SerializeZip(string name, string description, string body, IReadOnlyList<SkillFile> files)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true, StrictUtf8))
        {
            WriteUtf8Entry(archive, $"{name}/SKILL.md", SerializeMarkdown(name, description, body));
            foreach (var file in files)
                WriteUtf8Entry(archive, $"{name}/{file.Path}", file.Text);
        }
        return ms.ToArray();
    }

    private static void WriteUtf8Entry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = StrictUtf8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static bool TryValidateZipEntryPath(string fullName, out bool isDirectory, out string? error)
    {
        isDirectory = false;
        error = null;

        if (string.IsNullOrEmpty(fullName))
        {
            error = "Zip entry has an empty path.";
            return false;
        }

        if (fullName.Contains('\\') || fullName.Contains(':') || fullName.StartsWith('/'))
        {
            error = $"Invalid zip entry path '{fullName}'.";
            return false;
        }

        if (fullName.Any(char.IsControl))
        {
            error = $"Invalid control character in zip entry path '{fullName}'.";
            return false;
        }

        isDirectory = fullName.EndsWith('/');
        var trimmed = isDirectory ? fullName[..^1] : fullName;
        if (trimmed.Length == 0)
        {
            error = $"Invalid zip entry path '{fullName}'.";
            return false;
        }

        var segments = trimmed.Split('/');
        foreach (var seg in segments)
        {
            if (seg is "" or "." or "..")
            {
                error = $"Path traversal is not allowed in zip entry '{fullName}'.";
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
            error = SkillCopy.FilesTooLarge;
            return false;
        }

        try
        {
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
                    error = SkillCopy.FilesTooLarge;
                    return false;
                }
                ms.Write(buffer, 0, read);
            }

            bytes = ms.ToArray();
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            error = "The uploaded zip archive contains corrupted or unsupported entries.";
            return false;
        }
    }

    private static bool TrySplitFrontmatter(string normalized, out string yamlText, out string body)
    {
        yamlText = "";
        body = "";

        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
            return false;

        var rest = normalized[4..];
        var closeIndex = rest.IndexOf("\n---\n", StringComparison.Ordinal);
        if (closeIndex >= 0)
        {
            yamlText = rest[..closeIndex];
            body = rest[(closeIndex + 5)..];
            return true;
        }

        if (rest.EndsWith("\n---", StringComparison.Ordinal))
        {
            yamlText = rest[..^4];
            body = "";
            return true;
        }

        return false;
    }

    private static bool TryParseFrontmatter(
        string yamlText,
        out string? name,
        out string? description,
        out List<string> dropped,
        out string? error)
    {
        name = null;
        description = null;
        dropped = [];
        error = null;

        var stream = new YamlStream();
        try
        {
            using var reader = new StringReader(yamlText);
            stream.Load(reader);
        }
        catch (Exception ex) when (ex is YamlException or ArgumentException)
        {
            error = "SKILL.md frontmatter is not valid YAML.";
            return false;
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode mapping)
        {
            error = "SKILL.md frontmatter must be a YAML mapping with 'name' and 'description'.";
            return false;
        }

        foreach (var (keyNode, valueNode) in mapping.Children)
        {
            if (keyNode is not YamlScalarNode { Value: { } key })
                continue;

            if (string.Equals(key, "name", StringComparison.Ordinal))
            {
                if (valueNode is not YamlScalarNode scalar || scalar.Value is null)
                {
                    error = SkillCopy.NameRule;
                    return false;
                }
                name = scalar.Value.Trim();
            }
            else if (string.Equals(key, "description", StringComparison.Ordinal))
            {
                if (valueNode is not YamlScalarNode scalar || scalar.Value is null)
                {
                    error = SkillCopy.DescriptionRule;
                    return false;
                }
                description = scalar.Value.Trim();
            }
            else
            {
                dropped.Add($"frontmatter:{key}");
            }
        }

        if (name is null)
        {
            error = "SKILL.md frontmatter is missing 'name'.";
            return false;
        }

        if (description is null)
        {
            error = "SKILL.md frontmatter is missing 'description'.";
            return false;
        }

        return true;
    }
}
