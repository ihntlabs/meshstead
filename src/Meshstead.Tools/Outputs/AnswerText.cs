using Meshstead.Secrets;

namespace Meshstead.Tools;

/// <summary>
/// The one cleaning of text a tool or a job's check brought in, before it is kept or shown: ANSI escapes taken out (colour can split a
/// key), every held secret taken out in every spelling (<see cref="SecretForms.ScrubContent"/>), then whatever is shaped like a key masked (<see cref="KeyShapes.Mask"/>). In that
/// order: a held secret that holds a key shape (an access key id and its secret, saved as one) is found whole before the mask cuts it.
/// Used for a tool's answer (<c>ExecuteToolHandler</c>) and a job's check output (<c>RunCheckHandler</c>).
/// </summary>
public static class AnswerText
{
    /// <summary>
    /// <paramref name="text"/> cleaned; <see cref="SecretForms.Unchecked"/> when <paramref name="held"/> is null (the secrets could not
    /// be listed). <paramref name="removed"/> and <paramref name="masked"/> are counts to log, never what stood there.
    /// </summary>
    public static string Clean(string text, HeldSecrets? held, out int removed, out int masked) =>
        KeyShapes.Mask(SecretForms.ScrubContent(SecretForms.WithoutAnsi(text), held, out removed), out masked);
}
