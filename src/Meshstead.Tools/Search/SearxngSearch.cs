using System.Text.Json;
using Meshstead.Search;

namespace Meshstead.Tools;

/// <summary>
/// A SearXNG server of the org's own: <c>GET &lt;server&gt;/search?q=&lt;words&gt;&amp;format=json</c>, under any path the
/// server's address has. There is no key, and no count: the server answers with its first page. Hits are
/// <c>results[]</c>: <c>title</c>, <c>url</c> and <c>content</c>. A 403 means its settings do not allow the json format.
/// </summary>
public sealed class SearxngSearch : ISearchProvider
{
    /// <summary>The kind is named once, on the setting that chooses it (<see cref="SearchSetting.Searxng"/>).</summary>
    public string Kind => SearchSetting.Searxng;

    public async Task<SearchAnswer> SearchAsync(string query, int count, SearchAccess access, HttpMessageInvoker http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(http);
        // Only the server's scheme, host, port and path are used: never a name, password, query or fragment in its address.
        if (!Uri.TryCreate(access.Url?.Trim(), UriKind.Absolute, out var server)
            || (server.Scheme != Uri.UriSchemeHttp && server.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(server.Host))
            return SearchAnswer.Failed(SearchFault.Down);

        var root = server.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        var url = new Uri($"{root}{server.AbsolutePath.TrimEnd('/')}/search?q={Uri.EscapeDataString(query)}&format=json");
        using var request = SearchRequests.Get(url);
        return await SearchRequests.SendAsync(http, request, SearchFault.FormatOff, Read, ct);
    }

    private static IReadOnlyList<SearchHit>? Read(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array
            ? SearchRequests.Hits(results, "content")
            : null;
}
