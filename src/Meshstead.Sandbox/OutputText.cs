using System.Text;

namespace Meshstead.Sandbox;

/// <summary>How captured command output becomes text.</summary>
static class OutputText
{
    /// <summary>
    /// UTF-8, with every invalid sequence replaced by U+FFFD: that replacement is how the API tells damaged or binary
    /// output (FileContent.Binary). NULs are kept: the listing splits on them and a NUL also marks a binary file. When the
    /// bytes were <paramref name="cut"/> at the output cap, a character the cut split in two is dropped, not replaced:
    /// it was whole in the command's output. Never throws.
    /// </summary>
    public static string Decode(ReadOnlySpan<byte> bytes, bool cut)
    {
        if (bytes.IsEmpty) return "";
        // Encoding.UTF8 replaces invalid input. With flush false, a decoder keeps a trailing incomplete sequence back
        // instead of replacing it, which is exactly the character a cut split.
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        decoder.Convert(bytes, chars, flush: !cut, out _, out var used, out _);
        return new string(chars, 0, used);
    }
}
