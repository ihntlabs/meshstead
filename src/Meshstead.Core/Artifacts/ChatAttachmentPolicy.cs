using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Meshstead.Rooms;

namespace Meshstead.Artifacts;

/// <summary>
/// Safe MIME allow-list and byte-level content verification for user-uploaded chat attachments (<c>DataContent</c>).
/// Never trusts a file extension or declared MIME alone: images, audio, PDFs, and UTF-8 text/JSON files must match
/// their magic bytes or strict UTF-8 encoding, and active/executable types (HTML, SVG, JS, binaries) are refused.
/// </summary>
public static class ChatAttachmentPolicy
{
    public const int SniffHeadBytes = 64;

    /// <summary>Maximum byte size of a text attachment read into memory for UTF-8/JSON validation (2 MiB).</summary>
    public const long MaxTextValidationBytes = MediaSniffer.TextPreviewBytes;

    private static readonly FrozenDictionary<string, string> MimeAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["image/png"] = "image/png",
            ["image/jpeg"] = "image/jpeg",
            ["image/jpg"] = "image/jpeg",
            ["image/gif"] = "image/gif",
            ["image/webp"] = "image/webp",
            ["audio/mpeg"] = "audio/mpeg",
            ["audio/mp3"] = "audio/mpeg",
            ["audio/wav"] = "audio/wav",
            ["audio/x-wav"] = "audio/wav",
            ["audio/wave"] = "audio/wav",
            ["audio/ogg"] = "audio/ogg",
            ["audio/webm"] = "audio/webm",
            ["audio/mp4"] = "audio/mp4",
            ["audio/x-m4a"] = "audio/mp4",
            ["audio/flac"] = "audio/flac",
            ["application/pdf"] = "application/pdf",
            ["text/plain"] = "text/plain",
            ["text/markdown"] = "text/markdown",
            ["text/x-markdown"] = "text/markdown",
            ["text/csv"] = "text/csv",
            ["application/json"] = "application/json",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SafeTextFallbackExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "txt", "md", "markdown", "csv", "tsv", "json", "jsonl", "log", "yaml", "yml",
            "cs", "ts", "tsx", "js", "jsx", "mjs", "cjs", "py", "rb", "go", "rs", "java",
            "kt", "swift", "c", "h", "cpp", "hpp", "css", "scss", "sql", "sh", "toml", "ini", "conf", "env",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ImageTypes =
        new HashSet<string>(StringComparer.Ordinal) { "image/png", "image/jpeg", "image/gif", "image/webp" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> AudioTypes =
        new HashSet<string>(StringComparer.Ordinal) { "audio/mpeg", "audio/wav", "audio/ogg", "audio/webm", "audio/mp4", "audio/flac" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> TextTypes =
        new HashSet<string>(StringComparer.Ordinal) { "text/plain", "text/markdown", "text/csv", "application/json" }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsAllowedMediaType(string? mediaType) =>
        NormalizeDeclaredMime(mediaType) is { } canonical && MimeAliases.ContainsKey(canonical);

    public static bool IsImage(string mediaType) => ImageTypes.Contains(mediaType);

    public static bool IsAudio(string mediaType) => AudioTypes.Contains(mediaType);

    public static bool IsText(string mediaType) => TextTypes.Contains(mediaType);

    public static AttachmentKind KindOf(string mediaType)
    {
        if (IsImage(mediaType)) return AttachmentKind.Image;
        if (IsAudio(mediaType)) return AttachmentKind.Audio;
        return AttachmentKind.File;
    }

    /// <summary>
    /// Validates and classifies an uploaded stream's bytes against the safe MIME allow-list.
    /// Returns the canonical media type and <see cref="AttachmentKind"/>, or an error message if disallowed or mismatched.
    /// </summary>
    public static async Task<(ValidatedAttachment? Attachment, string? Error)> ValidateAsync(
        Stream content,
        string? declaredContentType,
        string? fileName,
        long size,
        CancellationToken ct)
    {
        if (size <= 0)
            return (null, "Empty files cannot be uploaded.");

        var declared = NormalizeDeclaredMime(declaredContentType);
        var ext = ArtifactFileNames.Extension(fileName ?? "");

        string? canonical = null;
        if (declared is not null)
        {
            if (MimeAliases.TryGetValue(declared, out var mapped))
            {
                canonical = mapped;
            }
            else if (declared == "application/octet-stream")
            {
                // Browsers often send application/octet-stream for markdown, code, or audio files.
                // Only infer from bytes or safe text extensions; never accept arbitrary binaries.
                canonical = null;
            }
            else
            {
                return (null, $"Unsupported file type '{declared}'. Allowed types: PNG, JPEG, GIF, WebP, MP3, WAV, OGG, WebM, M4A, FLAC, PDF, and plain text/Markdown/CSV/JSON files.");
            }
        }

        if (content.CanSeek) content.Position = 0;
        var head = new byte[SniffHeadBytes];
        var headLen = await ReadPrefixAsync(content, head, ct);
        var headSpan = head.AsSpan(0, headLen);

        if (canonical is null)
        {
            canonical = SniffBinary(headSpan, ext);
            if (canonical is null && ext is not null && SafeTextFallbackExtensions.Contains(ext))
            {
                canonical = ext is "json" or "jsonl" ? "application/json"
                    : ext is "md" or "markdown" ? "text/markdown"
                    : ext is "csv" ? "text/csv"
                    : "text/plain";
            }
            if (canonical is null)
                return (null, "Unsupported file type. Allowed types: PNG, JPEG, GIF, WebP, MP3, WAV, OGG, WebM, M4A, FLAC, PDF, and plain text/Markdown/CSV/JSON files.");
        }

        if (IsImage(canonical))
        {
            var sniffed = SniffImage(headSpan);
            if (sniffed != canonical)
                return (null, $"File contents do not match declared image type '{canonical}'.");
            return (new ValidatedAttachment(canonical, AttachmentKind.Image), null);
        }

        if (IsAudio(canonical))
        {
            if (!MatchesAudio(headSpan, canonical))
                return (null, $"File contents do not match declared audio type '{canonical}'.");
            return (new ValidatedAttachment(canonical, AttachmentKind.Audio), null);
        }

        if (canonical == "application/pdf")
        {
            if (!headSpan.StartsWith("%PDF-"u8))
                return (null, "File contents do not match PDF format.");
            return (new ValidatedAttachment("application/pdf", AttachmentKind.File), null);
        }

        // Text-based allow-listed types: verify strict UTF-8 with no NUL bytes (and valid JSON for application/json).
        if (size > MaxTextValidationBytes)
            return (null, $"Text files may not exceed {FileSizes.Text(MaxTextValidationBytes)}.");

        if (content.CanSeek) content.Position = 0;
        var bytes = new byte[size];
        var readTotal = 0;
        while (readTotal < bytes.Length)
        {
            var n = await content.ReadAsync(bytes.AsMemory(readTotal, bytes.Length - readTotal), ct);
            if (n == 0) break;
            readTotal += n;
        }
        var span = bytes.AsSpan(0, readTotal);
        if (!IsStrictUtf8Text(span))
            return (null, $"File contents are not valid UTF-8 text for '{canonical}'.");

        if (canonical == "application/json" && !IsValidJson(span))
            return (null, "File contents are not valid JSON.");

        return (new ValidatedAttachment(canonical, AttachmentKind.File), null);
    }

    public static string? NormalizeDeclaredMime(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return null;
        var semi = mediaType.IndexOf(';');
        var bare = (semi >= 0 ? mediaType[..semi] : mediaType).Trim().ToLowerInvariant();
        return bare.Length > 0 ? bare : null;
    }

    private static string? SniffBinary(ReadOnlySpan<byte> head, string? ext)
    {
        if (SniffImage(head) is { } img) return img;
        if (head.StartsWith("%PDF-"u8)) return "application/pdf";
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WAVE"u8)) return "audio/wav";
        if (head.StartsWith("OggS"u8)) return "audio/ogg";
        if (head.StartsWith("fLaC"u8)) return "audio/flac";
        if (head.StartsWith("ID3"u8) || IsMpegAudioFrameSync(head)) return "audio/mpeg";
        if (head.Length >= 4 && head[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }) && ext is "webm" or "weba") return "audio/webm";
        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8) && ext is "m4a" or "mp4") return "audio/mp4";
        return null;
    }

    private static string? SniffImage(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (head.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return "image/jpeg";
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8)) return "image/gif";
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }

    private static bool MatchesAudio(ReadOnlySpan<byte> head, string canonical) => canonical switch
    {
        "audio/mpeg" => head.StartsWith("ID3"u8) || IsMpegAudioFrameSync(head),
        "audio/wav" => head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WAVE"u8),
        "audio/ogg" => head.StartsWith("OggS"u8),
        "audio/flac" => head.StartsWith("fLaC"u8),
        "audio/webm" => head.Length >= 4 && head[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }),
        "audio/mp4" => head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8),
        _ => false,
    };

    private static bool IsMpegAudioFrameSync(ReadOnlySpan<byte> head) =>
        head.Length >= 2 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0 && (head[1] & 0x06) != 0x00;

    private static bool IsStrictUtf8Text(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IndexOf((byte)0) >= 0) return false;
        var decoder = Encoding.UTF8.GetDecoder();
        decoder.Fallback = DecoderFallback.ExceptionFallback;
        try
        {
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            decoder.GetChars(bytes, chars, flush: true);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool IsValidJson(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
            if (!reader.Read() || reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
                return false;
            reader.Skip();
            return !reader.Read();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<int> ReadPrefixAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}

public sealed record ValidatedAttachment(string MediaType, AttachmentKind Kind);
