namespace Meshstead.Secrets;

/// <summary>
/// The one cleaning of text a tool, a job's check, or a transcript reader brings in, before it is kept or shown:
/// ANSI escapes taken out, every held secret taken out in every spelling (<see cref="SecretForms.ScrubContent"/>),
/// then whatever is shaped like a key masked (<see cref="KeyShapes.Mask"/>).
/// </summary>
public static class AnswerText
{
    public static string Clean(string text, HeldSecrets? held, out int removed, out int masked) =>
        KeyShapes.Mask(SecretForms.ScrubContent(SecretForms.WithoutAnsi(text), held, out removed), out masked);
}
