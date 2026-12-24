using System.Text;
using System.Text.Json;

namespace Meshstead.Apps;

/// <summary>Outcome of server-side magic-byte and content validation for an uploaded app file.</summary>
public sealed record AppFileValidationResult(bool IsValid, string? ContentType, string? Error)
{
    public static AppFileValidationResult Ok(string contentType) => new(true, contentType, null);
    public static AppFileValidationResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// Validates uploaded app files from their raw bytes only (never trusting client MIME or extension).
/// Allows magic-byte-verified raster images (PNG, JPEG, GIF, WebP), PDF (<c>%PDF-</c>), and strict UTF-8
/// text/CSV/JSON while hard-rejecting SVG, HTML, XML, and script payloads.
/// </summary>
public static class AppFileValidator
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] PdfMagic = "%PDF-"u8.ToArray();
    private static readonly string[] ForbiddenTextOpenings = ["<!doctype", "<html", "<svg", "<?xml", "<script"];

    public static AppFileValidationResult Validate(
        ReadOnlySpan<byte> bytes,
        string? fileName = null,
        string? declaredContentType = null,
        int maxFileBytes = AppStorageSettings.DefaultMaxFileBytes)
    {
        if (bytes.IsEmpty)
            return AppFileValidationResult.Fail("Uploaded file is empty.");

        if (bytes.Length > maxFileBytes)
            return AppFileValidationResult.Fail($"Uploaded file exceeds the {AppStorageSettings.FormatBytes(maxFileBytes)} limit.");

        var imageMime = DetectImageMime(bytes);
        if (imageMime is not null)
            return AppFileValidationResult.Ok(imageMime);

        if (bytes.StartsWith(PdfMagic))
            return AppFileValidationResult.Ok("application/pdf");

        // Reject NUL bytes and invalid UTF-8 sequences for text formats.
        if (bytes.IndexOf((byte)0) >= 0)
            return AppFileValidationResult.Fail("Unsupported binary file type. Allowed: PNG, JPEG, GIF, WebP, PDF, plain text, CSV, and JSON.");

        string decoded;
        try
        {
            var payload = bytes.StartsWith(Utf8Bom) ? bytes[Utf8Bom.Length..] : bytes;
            decoded = StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            return AppFileValidationResult.Fail("Unsupported binary file type. Allowed: PNG, JPEG, GIF, WebP, PDF, plain text, CSV, and JSON.");
        }

        var trimmedHead = TrimLeadingWhitespace(bytes);
        foreach (var opening in ForbiddenTextOpenings)
        {
            if (trimmedHead.Length >= opening.Length && EqualsAsciiIgnoreCase(trimmedHead[..opening.Length], opening))
                return AppFileValidationResult.Fail("HTML, SVG, XML, and script files are not allowed in app file storage.");
        }

        if (IsJsonDocument(decoded))
            return AppFileValidationResult.Ok("application/json");

        var isCsvHint = (!string.IsNullOrWhiteSpace(fileName)
                && Path.GetExtension(fileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            || string.Equals(declaredContentType?.Split(';')[0].Trim(), "text/csv", StringComparison.OrdinalIgnoreCase);

        return AppFileValidationResult.Ok(isCsvHint ? "text/csv" : "text/plain");
    }

    private static string? DetectImageMime(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return "image/png";

        if (head.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
            return "image/jpeg";

        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
            return "image/gif";

        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
            return "image/webp";

        return null;
    }

    private static ReadOnlySpan<byte> TrimLeadingWhitespace(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Utf8Bom))
            bytes = bytes[Utf8Bom.Length..];

        while (!bytes.IsEmpty && bytes[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0x0B or 0x0C)
            bytes = bytes[1..];

        return bytes;
    }

    private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> bytes, string lowerAscii)
    {
        for (var i = 0; i < lowerAscii.Length; i++)
        {
            var b = bytes[i];
            if (b is >= (byte)'A' and <= (byte)'Z')
                b += 32;

            if (b != lowerAscii[i])
                return false;
        }

        return true;
    }

    private static bool IsJsonDocument(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] is not ('{' or '['))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
            return doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
