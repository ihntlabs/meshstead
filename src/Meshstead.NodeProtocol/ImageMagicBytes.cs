namespace Meshstead.NodeProtocol;

/// <summary>
/// Strict magic-byte validator for binary image payloads (<c>PNG</c>, <c>JPEG</c>, and <c>WebP</c>)
/// returned by local screenshot/CUA/MCP tools before chunked transfer over <c>/hubs/node</c>.
/// </summary>
public static class ImageMagicBytes
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];
    private static ReadOnlySpan<byte> RiffSignature => [0x52, 0x49, 0x46, 0x46]; // "RIFF"
    private static ReadOnlySpan<byte> WebpSignature => [0x57, 0x45, 0x42, 0x50]; // "WEBP"

    public static bool IsPng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= PngSignature.Length && bytes[..PngSignature.Length].SequenceEqual(PngSignature);

    public static bool IsJpeg(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= JpegSignature.Length && bytes[..JpegSignature.Length].SequenceEqual(JpegSignature);

    public static bool IsWebP(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 12
        && bytes[..4].SequenceEqual(RiffSignature)
        && bytes.Slice(8, 4).SequenceEqual(WebpSignature);

    /// <summary>
    /// Detects the image MIME type (<c>image/png</c>, <c>image/jpeg</c>, or <c>image/webp</c>) strictly
    /// from magic bytes. Returns false for unrecognized, empty, or spoofed payloads.
    /// </summary>
    public static bool TryDetectMimeType(ReadOnlySpan<byte> bytes, out string? mimeType)
    {
        if (IsPng(bytes))
        {
            mimeType = "image/png";
            return true;
        }
        if (IsJpeg(bytes))
        {
            mimeType = "image/jpeg";
            return true;
        }
        if (IsWebP(bytes))
        {
            mimeType = "image/webp";
            return true;
        }

        mimeType = null;
        return false;
    }

    /// <summary>
    /// Validates that <paramref name="bytes"/> has a valid PNG, JPEG, or WebP header and, when
    /// <paramref name="declaredMimeType"/> is provided, matches the declared MIME type.
    /// </summary>
    public static bool IsValidImage(ReadOnlySpan<byte> bytes, string? declaredMimeType = null)
    {
        if (!TryDetectMimeType(bytes, out var detected) || detected is null)
            return false;

        if (string.IsNullOrWhiteSpace(declaredMimeType))
            return true;

        var normalizedDeclared = declaredMimeType.Trim().ToLowerInvariant();
        if (normalizedDeclared == "image/jpg")
            normalizedDeclared = "image/jpeg";

        return string.Equals(detected, normalizedDeclared, StringComparison.Ordinal);
    }
}
