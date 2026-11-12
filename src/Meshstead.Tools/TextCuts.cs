namespace Meshstead.Tools;

/// <summary>Where text is cut: never between the two halves of a surrogate pair (an emoji, say).</summary>
internal static class TextCuts
{
    /// <summary>
    /// <paramref name="at"/>, or one earlier when it falls between the halves of a surrogate pair: a cut that ends there
    /// keeps the whole character out, and a page that starts there takes the whole character in.
    /// </summary>
    public static int End(string text, int at) =>
        at > 0 && at < text.Length && char.IsHighSurrogate(text[at - 1]) && char.IsLowSurrogate(text[at]) ? at - 1 : at;
}
