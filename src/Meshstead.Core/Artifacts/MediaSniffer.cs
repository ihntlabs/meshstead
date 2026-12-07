namespace Meshstead.Artifacts;

/// <summary>How a file is shown in the chat.</summary>
public enum FileDisplay
{
    /// <summary>Inline, as a picture.</summary>
    Image,

    /// <summary>As a text preview.</summary>
    Text,

    /// <summary>As a row to download.</summary>
    Download,
}

/// <summary>
/// What a file is, by its bytes. <paramref name="Source"/> is true for text that looks like a page or a document
/// (HTML, SVG, XML): it is shown as its source and never as the thing itself.
/// </summary>
public sealed record Sniffed(string MediaType, FileDisplay Display, bool Source);

/// <summary>
/// Decides a file's media type from its bytes alone: never from its name, and never from what the agent or a server said
/// it was. The browser is only ever told one of a few types, and a file that is not a known picture is served as text or
/// as a download, so it can't be made to run.
/// </summary>
public static class MediaSniffer
{
    /// <summary>A picture is shown inline up to this many bytes (10 MiB); a larger one is a download row.</summary>
    public const long InlineImageBytes = 10_485_760;

    /// <summary>Text gets a preview up to this many bytes (2 MiB); a larger file is a download row.</summary>
    public const long TextPreviewBytes = 2_097_152;

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly string[] SourceOpenings = ["<!doctype html", "<html", "<svg", "<?xml"];

    /// <summary>
    /// <paramref name="head"/> is the start of the file (a few hundred bytes are enough) and <paramref name="size"/> its
    /// whole length. <paramref name="wholeIsUtf8Text"/> and <paramref name="wholeIsJson"/> read the whole file, so they
    /// are asked only when the head and the size leave the answer open: the first for strict UTF-8 with no NUL, the second
    /// for a file whose root is an object or an array.
    /// </summary>
    public static Sniffed Sniff(ReadOnlySpan<byte> head, long size, Func<bool> wholeIsUtf8Text, Func<bool> wholeIsJson)
    {
        var image = ImageType(head);
        if (image is not null)
        {
            return new Sniffed(image, size <= InlineImageBytes ? FileDisplay.Image : FileDisplay.Download, false);
        }

        if (size <= TextPreviewBytes && wholeIsUtf8Text())
        {
            if (OpensLikeSource(head))
            {
                return new Sniffed("text/plain", FileDisplay.Text, true);
            }

            return wholeIsJson()
                ? new Sniffed("application/json", FileDisplay.Text, false)
                : new Sniffed("text/plain", FileDisplay.Text, false);
        }

        return new Sniffed("application/octet-stream", FileDisplay.Download, false);
    }

    private static string? ImageType(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }

        if (head.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
        {
            return "image/jpeg";
        }

        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
        {
            return "image/gif";
        }

        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }

        return null;
    }

    // After an optional BOM and any whitespace, does the text open like a page or a document?
    private static bool OpensLikeSource(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(Utf8Bom))
        {
            head = head[Utf8Bom.Length..];
        }

        while (!head.IsEmpty && head[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0x0B or 0x0C)
        {
            head = head[1..];
        }

        foreach (var opening in SourceOpenings)
        {
            if (head.Length >= opening.Length && IsAsciiIgnoreCase(head[..opening.Length], opening))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAsciiIgnoreCase(ReadOnlySpan<byte> bytes, string lowerAscii)
    {
        for (var i = 0; i < lowerAscii.Length; i++)
        {
            var b = bytes[i];
            if (b is >= (byte)'A' and <= (byte)'Z')
            {
                b += 32;
            }

            if (b != lowerAscii[i])
            {
                return false;
            }
        }

        return true;
    }
}
