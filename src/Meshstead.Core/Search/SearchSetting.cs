namespace Meshstead.Search;

/// <summary>
/// The org's web search service, chosen by an admin: one document per org, whose <see cref="Id"/> is the org's id. No setting
/// means search is off. <see cref="Kind"/> is <see cref="Brave"/> (Brave's Search API, with a key) or <see cref="Searxng"/> (a
/// SearXNG server of the org's own, at <see cref="Url"/>). The key is kept only in encrypted form, as a model provider's is
/// (<see cref="Meshstead.Secrets.ISecretProtector"/>), and never read back to anyone. <see cref="UpdatedAt"/> and
/// <see cref="UpdatedBy"/> say who saved it and when; there is no audit row, as there is none for a model key.
/// In Core because the agent module checks whether it exists; read in the tools module, whose own document it is.
/// </summary>
public sealed class SearchSetting
{
    /// <summary>The name of the tool this setting turns on.</summary>
    public const string ToolName = "web_search";

    // The kinds are named here, once: the admin routes and the search adapters (BraveSearch, SearxngSearch) read these. Core can't
    // reference the tools module, which references Core, so the pair lives on the setting.

    /// <summary>Brave's Search API, with a key.</summary>
    public const string Brave = "brave";

    /// <summary>A SearXNG server, at <see cref="Url"/>, with no key.</summary>
    public const string Searxng = "searxng";

    /// <summary>The org's id.</summary>
    public Guid Id { get; set; }

    public string Kind { get; set; } = Brave;

    /// <summary>The SearXNG server's address; null for Brave.</summary>
    public string? Url { get; set; }

    /// <summary>Brave's key, encrypted by <see cref="Meshstead.Secrets.ISecretProtector"/>. Never the key itself; null for SearXNG.</summary>
    public string? ProtectedKey { get; set; }

    /// <summary>The key's last four characters, kept only for keys of 12 characters or more.</summary>
    public string? KeyLast4 { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The person who last saved this setting.</summary>
    public Guid UpdatedBy { get; set; }

    /// <summary>Leaves the encrypted key out.</summary>
    public override string ToString() =>
        $"{nameof(SearchSetting)} {{ Id = {Id}, Kind = {Kind}, Url = {Url}, KeyLast4 = {KeyLast4}, UpdatedAt = {UpdatedAt}, UpdatedBy = {UpdatedBy} }}";
}
