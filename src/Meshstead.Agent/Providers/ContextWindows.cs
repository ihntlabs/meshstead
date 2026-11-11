using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meshstead.Agents;

namespace Meshstead.Providers;

/// <summary>
/// How big a model's context window is. The agent's own setting and a limit an overflow error taught (kept in memory
/// until the process restarts) come first, and when both are known the smaller wins: the server refusing a prompt as
/// too long is its ground truth, which a setting can lower but not raise. Then what the provider reports; then the
/// assumed default. A learned limit is kept only when it is below the window that was in use, so it can only shrink
/// the window, never grow it. A singleton.
/// </summary>
public sealed partial class ContextWindows
{
    private readonly ConcurrentDictionary<(string Provider, string Model), int> learned = new();

    /// <summary>
    /// The window for <paramref name="agent"/>: the smaller of its <see cref="AgentDefinition.ContextWindow"/> and a
    /// learned limit, whichever of them is known; else what its provider reports, else <paramref name="assumed"/>.
    /// The provider is asked only when needed.
    /// </summary>
    public async Task<int> WindowAsync(AgentDefinition agent, IAgentChatClientFactory providers, int assumed, CancellationToken ct)
    {
        var learnedLimit = Learned(agent.Provider, agent.Model);
        if (agent.ContextWindow is { } set) return learnedLimit is { } limit ? Math.Min(set, limit) : set;
        return learnedLimit
            ?? await providers.ContextWindowAsync(agent.Provider, agent.Model, ct)
            ?? assumed;
    }

    /// <summary>The limit an overflow taught for this provider and model, or null.</summary>
    public int? Learned(string provider, string model) =>
        learned.TryGetValue(Key(provider, model), out var limit) ? limit : null;

    /// <summary>
    /// Remembers the limit an overflow error states, when it states one below <paramref name="inUse"/>, the window
    /// the failed call was sized for. A lower limit already remembered is kept. True when something was learned.
    /// </summary>
    public bool Learn(string provider, string model, string message, int inUse)
    {
        if (FromOverflowMessage(message) is not { } limit || limit >= inUse) return false;
        learned.AddOrUpdate(Key(provider, model), limit, (_, known) => Math.Min(known, limit));
        return true;
    }

    /// <summary>Forgets everything learned. For tests.</summary>
    public void Clear() => learned.Clear();

    // Provider names ignore case everywhere (ProviderDirectory); model ids are the provider's own and do not.
    private static (string, string) Key(string provider, string model) => (provider.ToUpperInvariant(), model);

    /// <summary>
    /// The window a provider's <c>GET /models</c> answer gives for <paramref name="model"/>: the entry under
    /// <c>data</c> whose <c>id</c> equals the model (ordinal), and the first positive integer of its
    /// <c>context_length</c>, <c>context_window</c>, <c>max_model_len</c> and <c>meta.n_ctx</c>, in that order.
    /// Anything else, including JSON that cannot be read, is null.
    /// <para>
    /// The order trusts <c>context_length</c> first, and that field can be stale, hand-written metadata: on the Halo,
    /// llama-swap listed the 27B model at 131072 while its engine reported <c>max_model_len</c> 262144. Taking the
    /// smaller number fails safe (the thread is summarised early), and an agent's own setting overrides it.
    /// </para>
    /// </summary>
    public static int? FromModelsJson(string json, string model)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var entry in data.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                    || !string.Equals(id.GetString(), model, StringComparison.Ordinal))
                    continue;

                return Positive(entry, "context_length")
                    ?? Positive(entry, "context_window")
                    ?? Positive(entry, "max_model_len")
                    ?? (entry.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object ? Positive(meta, "n_ctx") : null);
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? Positive(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var n) && n > 0 ? n : null;

    // After the phrase and a short gap, the first run of digits (commas allowed) and only that. A number further on
    // ("…is 512 tokens. You requested 70000") is not the limit.
    [GeneratedRegex(@"(?:maximum context length is|context length of|context window of|maximum of|context size)\D{0,16}?(?<n>\d[\d,]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OverflowLimit();

    /// <summary>
    /// The limit an overflow error states: the first integer after <c>maximum context length is</c>,
    /// <c>context length of</c>, <c>context window of</c>, <c>maximum of</c> or <c>context size</c> (llama.cpp's server
    /// says "exceeds the available context size (8192 tokens)") (ignoring case), when it has 4 to 8
    /// digits (commas allowed). A first integer of another length is not taken, and no later number stands in for
    /// it. Null when there is none.
    /// </summary>
    public static int? FromOverflowMessage(string message)
    {
        foreach (Match match in OverflowLimit().Matches(message))
        {
            var digits = match.Groups["n"].Value.Replace(",", "", StringComparison.Ordinal);
            if (digits.Length is >= 4 and <= 8 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
                return n;
        }
        return null;
    }
}
