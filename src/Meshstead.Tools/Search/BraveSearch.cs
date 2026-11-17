using System.Globalization;
using System.Text.Json;
using Meshstead.Search;

namespace Meshstead.Tools;

/// <summary>
/// Brave's Search API: <c>GET https://api.search.brave.com/res/v1/web/search?q=&lt;words&gt;&amp;count=&lt;n&gt;</c> with the
/// key in <c>X-Subscription-Token</c>. Hits are <c>web.results[]</c>: <c>title</c>, <c>url</c> and <c>description</c>; an
/// answer with no <c>web</c> found nothing.
/// </summary>
public sealed class BraveSearch : ISearchProvider
{
    private const string Endpoint = "https://api.search.brave.com/res/v1/web/search";

    /// <summary>The kind is named once, on the setting that chooses it (<see cref="SearchSetting.Brave"/>).</summary>
    public string Kind => SearchSetting.Brave;

    public async Task<SearchAnswer> SearchAsync(string query, int count, SearchAccess access, HttpMessageInvoker http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(http);
        // No key, or one that can't be a header's value: nothing is sent, as Brave would refuse it.
        if (access.Key is not { Length: > 0 } key || !key.All(c => c is > ' ' and < '\u007f')) return SearchAnswer.Failed(SearchFault.KeyRefused);

        var url = new Uri($"{Endpoint}?q={Uri.EscapeDataString(query)}&count={count.ToString(CultureInfo.InvariantCulture)}");
        using var request = SearchRequests.Get(url);
        request.Headers.TryAddWithoutValidation("X-Subscription-Token", key);
        return await SearchRequests.SendAsync(http, request, SearchFault.KeyRefused, Read, ct);
    }

    private static IReadOnlyList<SearchHit>? Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("web", out var web) || web.ValueKind == JsonValueKind.Null) return [];
        if (web.ValueKind != JsonValueKind.Object) return null;
        if (!web.TryGetProperty("results", out var results) || results.ValueKind == JsonValueKind.Null) return [];
        return results.ValueKind == JsonValueKind.Array ? SearchRequests.Hits(results, "description") : null;
    }
}
