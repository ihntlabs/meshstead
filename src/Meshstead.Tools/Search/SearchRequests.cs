using System.Buffers;
using System.Net;
using System.Text.Json;

namespace Meshstead.Tools;

/// <summary>
/// What the two search adapters share: the request they both start from, and how an answer is read. A request carries
/// the words, the count, the key (Brave only), <c>Accept</c> and the user agent, and nothing else. An answer that is not
/// a 2xx is never read: a service can echo the key or the words back in its error.
/// </summary>
internal static class SearchRequests
{
    public const string UserAgent = "Meshstead-web_search/1.0";

    /// <summary>The most of an answer that is read, counted after it is decompressed.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>A GET of <paramref name="url"/> with <c>Accept: application/json</c> and the user agent, and no other header.</summary>
    public static HttpRequestMessage Get(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd(UserAgent);
        return request;
    }

    /// <summary>
    /// Sends <paramref name="request"/> and reads its answer with <paramref name="read"/>, which gives null for JSON that is
    /// not the service's shape. A 403 is <paramref name="forbidden"/>; see <see cref="FaultOf"/> for the rest. Throws only on
    /// <paramref name="ct"/>'s cancel.
    /// </summary>
    public static async Task<SearchAnswer> SendAsync(HttpMessageInvoker http, HttpRequestMessage request, SearchFault forbidden,
        Func<JsonElement, IReadOnlyList<SearchHit>?> read, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (FaultOf(response.StatusCode, forbidden) is { } fault) return SearchAnswer.Failed(fault);
            return await ReadAsync(response, read, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            return SearchAnswer.Failed(SearchFault.Unreadable);
        }
        catch (Exception)
        {
            // A connection that failed, a timeout of the handler's own (a cancel nobody asked for), a read that broke off:
            // nothing about any of them is kept, so nothing the service said can be passed on.
            return SearchAnswer.Failed(SearchFault.Down);
        }
    }

    /// <summary>
    /// Null for a 2xx. A redirect (never followed: the key would go wherever it pointed) is
    /// <see cref="SearchFault.Unreadable"/>; 401 <see cref="SearchFault.KeyRefused"/>; 403 <paramref name="forbidden"/>;
    /// 402 and 429 <see cref="SearchFault.Limit"/>; 408 and 5xx <see cref="SearchFault.Down"/>; anything else
    /// <see cref="SearchFault.Unreadable"/>.
    /// </summary>
    private static SearchFault? FaultOf(HttpStatusCode status, SearchFault forbidden) => (int)status switch
    {
        >= 200 and <= 299 => null,
        401 => SearchFault.KeyRefused,
        403 => forbidden,
        402 or 429 => SearchFault.Limit,
        408 or >= 500 => SearchFault.Down,
        _ => SearchFault.Unreadable,
    };

    private static async Task<SearchAnswer> ReadAsync(HttpResponseMessage response, Func<JsonElement, IReadOnlyList<SearchHit>?> read,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxBytes);
        try
        {
            // The stream the handler hands back is already decompressed, so this counts what the answer becomes, not
            // what it took on the wire.
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var total = 0;
            while (total < MaxBytes)
            {
                var n = await body.ReadAsync(buffer.AsMemory(total, MaxBytes - total), ct);
                if (n == 0) break;
                total += n;
            }
            if (total == MaxBytes && await body.ReadAsync(new byte[1], ct) > 0) return SearchAnswer.Failed(SearchFault.Unreadable);

            using var json = JsonDocument.Parse(buffer.AsMemory(0, total));
            return read(json.RootElement) is { } hits ? new SearchAnswer(hits) : SearchAnswer.Failed(SearchFault.Unreadable);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The hits in <paramref name="results"/>, a JSON array: each object's <c>title</c>, <c>url</c> and
    /// <paramref name="snippet"/>, as strings ("" for any that is missing or not a string). Anything that is not an
    /// object is skipped.
    /// </summary>
    public static IReadOnlyList<SearchHit> Hits(JsonElement results, string snippet)
    {
        var hits = new List<SearchHit>();
        foreach (var item in results.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            hits.Add(new SearchHit(Text(item, "title"), Text(item, "url"), Text(item, snippet)));
        }
        return hits;
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
