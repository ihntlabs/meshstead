using Meshstead.Secrets;

namespace Meshstead.Tools.Mcp;

/// <summary>
/// Scrubs sealed environment tokens and bridge session auth tokens from MCP stderr tails, error messages, and diagnostic logs.
/// Uses <see cref="HeldSecrets"/> for full encoding coverage on secrets >= <see cref="SecretForms.MinLength"/> and exact raw
/// replacement for shorter tokens (>= 4 chars) so test/short tokens never leak either.
/// </summary>
internal sealed class McpSecretScrubber
{
    private const int MinRawScrubLength = 4;

    private readonly string[] _rawSecrets;
    private readonly HeldSecrets _held;

    public McpSecretScrubber(IReadOnlyDictionary<string, string>? env, params string?[] extraSecrets)
    {
        var all = new List<string>();
        if (env is not null)
        {
            foreach (var val in env.Values)
            {
                if (!string.IsNullOrEmpty(val))
                    all.Add(val);
            }
        }
        foreach (var extra in extraSecrets)
        {
            if (!string.IsNullOrEmpty(extra))
                all.Add(extra);
        }

        _rawSecrets =
        [
            .. all
                .Where(s => s.Length >= MinRawScrubLength)
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(s => s.Length),
        ];
        _held = HeldSecrets.Of(_rawSecrets);
    }

    public bool IsEmpty => _rawSecrets.Length == 0;

    public string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text) || IsEmpty)
            return text ?? "";

        var cleaned = SecretForms.WithoutAnsi(text);
        if (!_held.IsEmpty)
            cleaned = _held.Clean(cleaned);

        foreach (var raw in _rawSecrets)
        {
            if (cleaned.Contains(raw, StringComparison.Ordinal))
                cleaned = cleaned.Replace(raw, SecretForms.Removed, StringComparison.Ordinal);
        }

        return cleaned;
    }
}
