namespace Meshstead.Tools;

/// <summary>
/// One result of a search: its title, its address and a short extract, as the service gave them (before
/// <c>SearchHits.Shape</c>) or as the model is shown them (after).
/// </summary>
public sealed record SearchHit(string Title, string Url, string Snippet);

/// <summary>
/// Why a search found nothing to show. <see cref="KeyRefused"/>: the service refused the key. <see cref="Limit"/>: the
/// account's limit or credit is used up for now. <see cref="Down"/>: the service could not be reached, or did not answer
/// in time or well. <see cref="Unreadable"/>: it answered with something that is not a list of results (a redirect, any
/// other refusal, or a body that is not the expected JSON or is too large). <see cref="FormatOff"/>: a SearXNG server whose
/// settings do not allow the json format.
/// </summary>
public enum SearchFault { KeyRefused, Limit, Down, Unreadable, FormatOff }

/// <summary>
/// What a search found: its <paramref name="Hits"/>, possibly none; or, when it failed, no hits and its
/// <paramref name="Fault"/>. Nothing a service sent with a failure is kept.
/// </summary>
public sealed record SearchAnswer(IReadOnlyList<SearchHit> Hits, SearchFault? Fault = null)
{
    public static SearchAnswer Failed(SearchFault f) => new([], f);
}

/// <summary>
/// Where a search is sent and with what: the server's address (<paramref name="Url"/>, for a service the org runs) and
/// the service's key (<paramref name="Key"/>), either of which a service may not need. Its <see cref="ToString"/> leaves
/// the key out.
/// </summary>
public sealed record SearchAccess(string? Url, string? Key)
{
    public override string ToString() => $"SearchAccess {{ Url = {Url}, KeySet = {!string.IsNullOrEmpty(Key)} }}";
}

/// <summary>
/// One search service. It is given only the words to search for, how many results are wanted and where and how to send
/// them, and nothing about the turn, the room or the person who asked: so it has nothing about them to send.
/// </summary>
public interface ISearchProvider
{
    /// <summary>The service's name in an org's setting, such as <c>brave</c>.</summary>
    string Kind { get; }

    /// <summary>
    /// Sends <paramref name="query"/> through <paramref name="http"/> and reads the hits from the answer. Never throws,
    /// except when <paramref name="ct"/> is cancelled: every failure is a <see cref="SearchAnswer.Failed"/>.
    /// </summary>
    Task<SearchAnswer> SearchAsync(string query, int count, SearchAccess access, HttpMessageInvoker http, CancellationToken ct);
}
