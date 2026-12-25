using Meshstead.Memories;
using Meshstead.Secrets;

namespace Meshstead.Decisions;

/// <summary>
/// Prepares conversation text before sending it to an external System-One decision classifier:
/// lists held secrets (failing closed), scrubs held secrets and well-known key shapes, preserves newlines
/// for multi-line transcript readability, and returns <see langword="null"/> if any secret was found.
/// </summary>
public static class DecisionInputScrubber
{
    public const int MaxInputChars = 12_000;

    public static Task<string?> ScrubAsync(string input, IEnumerable<IKnownSecrets> secrets, CancellationToken ct) =>
        ScrubAsync(input, uncutTexts: null, secrets, ct);

    public static async Task<string?> ScrubAsync(
        string input,
        IReadOnlyList<string>? uncutTexts,
        IEnumerable<IKnownSecrets> secrets,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        var rawListed = new List<string>();
        HeldSecrets held;
        try
        {
            var listed = new List<string>();
            foreach (var source in secrets)
            {
                var items = await source.ListAsync(ct);
                rawListed.AddRange(items);
                listed.AddRange(source.ForContent(items));
            }
            held = HeldSecrets.Of(listed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }

        if (uncutTexts is not null)
        {
            foreach (var raw in uncutTexts)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                if (!IsCleanText(raw, rawListed, held, out _))
                    return null;
            }
        }

        if (!IsCleanText(input, rawListed, held, out var cleaned))
            return null;

        var trimmed = cleaned.Trim();
        if (trimmed.Length == 0)
            return null;

        return trimmed.Length <= MaxInputChars ? trimmed : trimmed[^MaxInputChars..];
    }

    private static bool IsCleanText(string text, IReadOnlyList<string> rawListed, HeldSecrets held, out string cleaned)
    {
        if (KeyShapes.Carries(text, rawListed))
        {
            cleaned = "";
            return false;
        }

        cleaned = AnswerText.Clean(text, held, out var removed, out var masked);
        if (removed > 0 || masked > 0
            || cleaned.Contains(SecretForms.Removed, StringComparison.Ordinal)
            || cleaned.Contains(SecretForms.Unchecked, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }
}
