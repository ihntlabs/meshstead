using System.Text.Json;
using Marten;
using Meshstead.Gifs;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record GifItem(
    string Id,
    string Title,
    string Url,
    string PreviewUrl,
    int Width,
    int Height,
    int PreviewWidth,
    int PreviewHeight);

public sealed record GifPage(IReadOnlyList<GifItem> Items, int Page, bool HasNext);

public sealed record GifStatusView(bool Enabled);

public interface IKlipyClient
{
    Task<GifPage> TrendingAsync(string appKey, string customerId, int page, int perPage, CancellationToken ct);
    Task<GifPage> SearchAsync(string appKey, string customerId, string query, int page, int perPage, CancellationToken ct);
}

public sealed class KlipyUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class KlipyClient(IHttpClientFactory http) : IKlipyClient
{
    public const string HttpClientName = "klipy";

    public Task<GifPage> TrendingAsync(string appKey, string customerId, int page, int perPage, CancellationToken ct)
    {
        var url = $"https://api.klipy.com/api/v1/{Uri.EscapeDataString(appKey)}/gifs/trending?page={page}&per_page={perPage}&customer_id={Uri.EscapeDataString(customerId)}";
        return FetchAsync(url, page, ct);
    }

    public Task<GifPage> SearchAsync(string appKey, string customerId, string query, int page, int perPage, CancellationToken ct)
    {
        var url = $"https://api.klipy.com/api/v1/{Uri.EscapeDataString(appKey)}/gifs/search?q={Uri.EscapeDataString(query)}&page={page}&per_page={perPage}&customer_id={Uri.EscapeDataString(customerId)}";
        return FetchAsync(url, page, ct);
    }

    private async Task<GifPage> FetchAsync(string url, int page, CancellationToken ct)
    {
        try
        {
            var client = http.CreateClient(HttpClientName);
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                throw new KlipyUnavailableException($"KLIPY returned {(int)response.StatusCode}.");

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return ParsePage(doc.RootElement, page);
        }
        catch (KlipyUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new KlipyUnavailableException("Failed to fetch GIFs from KLIPY.", ex);
        }
    }

    internal static GifPage ParsePage(JsonElement root, int page)
    {
        var items = new List<GifItem>();
        var hasNext = false;

        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
        {
            if (dataEl.TryGetProperty("has_next", out var hn) && hn.ValueKind is JsonValueKind.True or JsonValueKind.False)
                hasNext = hn.GetBoolean();

            if (dataEl.TryGetProperty("data", out var listEl) && listEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in listEl.EnumerateArray())
                {
                    if (TryParseKlipyItem(el, out var item)) items.Add(item);
                }
                return new GifPage(items, page, hasNext);
            }
        }

        if (root.TryGetProperty("has_next", out var rootHn) && rootHn.ValueKind is JsonValueKind.True or JsonValueKind.False)
            hasNext = rootHn.GetBoolean();

        if (root.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in resultsEl.EnumerateArray())
            {
                if (TryParseTenorCompatItem(el, out var item)) items.Add(item);
            }
        }

        return new GifPage(items, page, hasNext);
    }

    private static bool TryParseKlipyItem(JsonElement el, out GifItem item)
    {
        item = default!;
        var id = ReadId(el);
        var title = ReadString(el, "title") ?? ReadString(el, "slug") ?? "GIF";

        if (!el.TryGetProperty("file", out var fileObj) && !el.TryGetProperty("files", out fileObj))
            return false;
        if (fileObj.ValueKind != JsonValueKind.Object) return false;

        var full = PickMedia(fileObj, ["hd", "md", "sm", "xs"]);
        var preview = PickMedia(fileObj, ["sm", "xs", "md", "hd"]) ?? full;
        if (full is null || preview is null) return false;

        item = new GifItem(id, title, full.Value.Url, preview.Value.Url, full.Value.Width, full.Value.Height, preview.Value.Width, preview.Value.Height);
        return true;
    }

    private static bool TryParseTenorCompatItem(JsonElement el, out GifItem item)
    {
        item = default!;
        var id = ReadId(el);
        var title = ReadString(el, "content_description") ?? ReadString(el, "title") ?? "GIF";
        if (!el.TryGetProperty("media_formats", out var mf) || mf.ValueKind != JsonValueKind.Object) return false;

        var full = ReadFormat(mf, "gif") ?? ReadFormat(mf, "mediumgif") ?? ReadFormat(mf, "tinygif");
        var preview = ReadFormat(mf, "tinygif") ?? ReadFormat(mf, "mediumgif") ?? full;
        if (full is null || preview is null) return false;

        item = new GifItem(id, title, full.Value.Url, preview.Value.Url, full.Value.Width, full.Value.Height, preview.Value.Width, preview.Value.Height);
        return true;
    }

    private static (string Url, int Width, int Height)? PickMedia(JsonElement fileObj, string[] sizes)
    {
        foreach (var size in sizes)
        {
            if (!fileObj.TryGetProperty(size, out var sizeObj) || sizeObj.ValueKind != JsonValueKind.Object) continue;
            foreach (var fmt in new[] { "gif", "webp" })
            {
                if (!sizeObj.TryGetProperty(fmt, out var fmtObj) || fmtObj.ValueKind != JsonValueKind.Object) continue;
                var url = ReadString(fmtObj, "url");
                if (!IsTrustedKlipyUrl(url)) continue;
                var w = ReadInt(fmtObj, "width");
                var h = ReadInt(fmtObj, "height");
                return (url!, w, h);
            }
        }
        return null;
    }

    private static (string Url, int Width, int Height)? ReadFormat(JsonElement mf, string key)
    {
        if (!mf.TryGetProperty(key, out var obj) || obj.ValueKind != JsonValueKind.Object) return null;
        var url = ReadString(obj, "url");
        if (!IsTrustedKlipyUrl(url)) return null;
        var w = 0;
        var h = 0;
        if (obj.TryGetProperty("dims", out var dims) && dims.ValueKind == JsonValueKind.Array && dims.GetArrayLength() >= 2)
        {
            w = dims[0].ValueKind == JsonValueKind.Number ? dims[0].GetInt32() : 0;
            h = dims[1].ValueKind == JsonValueKind.Number ? dims[1].GetInt32() : 0;
        }
        return (url!, w, h);
    }

    private static bool IsTrustedKlipyUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        var host = uri.Host;
        return string.Equals(host, "klipy.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".klipy.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadId(JsonElement el)
    {
        if (!el.TryGetProperty("id", out var idEl)) return Guid.NewGuid().ToString("N");
        return idEl.ValueKind switch
        {
            JsonValueKind.String => idEl.GetString() ?? Guid.NewGuid().ToString("N"),
            JsonValueKind.Number => idEl.GetRawText(),
            _ => Guid.NewGuid().ToString("N"),
        };
    }

    private static string? ReadString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static int ReadInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : 0;
}

public static class GifAccess
{
    public const string NotEnabledTitle = "KLIPY GIFs are not enabled for this organization.";
    public const string QueryRequiredTitle = "A search query is required.";
    public const string UpstreamErrorTitle = "Could not load GIFs from KLIPY right now.";

    public sealed record KlipyKey(string Value);

    public static async Task<(ProblemDetails, KlipyKey?)> LoadKeyAsync(
        Guid orgId,
        IQuerySession session,
        ISecretProtector protector,
        CancellationToken ct)
    {
        var setting = await session.LoadAsync<GifSetting>(orgId, ct);
        if (setting is not { Enabled: true, HasKey: true } || !protector.TryUnprotect(setting.ProtectedKey!, out var key) || string.IsNullOrEmpty(key))
            return (Refusals.Conflict(NotEnabledTitle), null);

        return (WolverineContinue.NoProblems, new KlipyKey(key));
    }
}

public static class GifStatusEndpoint
{
    public static Task<GifSetting?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<GifSetting>(caller.OrgId, ct);

    [WolverineGet("/api/gifs/status")]
    public static GifStatusView Get([NotBody] GifSetting? setting) =>
        new(setting is { Enabled: true, HasKey: true });
}

public static class TrendingGifsEndpoint
{
    public static Task<(ProblemDetails, GifAccess.KlipyKey?)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        ISecretProtector protector,
        CancellationToken ct) =>
        GifAccess.LoadKeyAsync(caller.OrgId, session, protector, ct);

    [WolverineGet("/api/gifs/trending")]
    public static async Task<IResult> Get(
        [NotBody] GifAccess.KlipyKey key,
        [NotBody] Person caller,
        IKlipyClient klipy,
        CancellationToken ct,
        int page = 1,
        int perPage = 24)
    {
        var clampedPage = Math.Max(1, page);
        var clampedPerPage = Math.Clamp(perPage, 1, 50);
        try
        {
            var result = await klipy.TrendingAsync(key.Value, caller.Id.ToString(), clampedPage, clampedPerPage, ct);
            return TypedResults.Ok(result);
        }
        catch (KlipyUnavailableException)
        {
            return TypedResults.Problem(new ProblemDetails { Status = StatusCodes.Status502BadGateway, Title = GifAccess.UpstreamErrorTitle });
        }
    }
}

public static class SearchGifsEndpoint
{
    public sealed record ValidatedQuery(string Value);

    public static Task<(ProblemDetails, GifAccess.KlipyKey?)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        ISecretProtector protector,
        CancellationToken ct) =>
        GifAccess.LoadKeyAsync(caller.OrgId, session, protector, ct);

    public static (ProblemDetails, ValidatedQuery?) Validate(string? q = null)
    {
        var query = q?.Trim();
        if (string.IsNullOrEmpty(query) || query.Length > 200)
            return (Refusals.BadRequest(GifAccess.QueryRequiredTitle), null);

        return (WolverineContinue.NoProblems, new ValidatedQuery(query));
    }

    [WolverineGet("/api/gifs/search")]
    public static async Task<IResult> Get(
        [NotBody] GifAccess.KlipyKey key,
        [NotBody] ValidatedQuery query,
        [NotBody] Person caller,
        IKlipyClient klipy,
        CancellationToken ct,
        string? q = null,
        int page = 1,
        int perPage = 24)
    {
        var clampedPage = Math.Max(1, page);
        var clampedPerPage = Math.Clamp(perPage, 1, 50);
        try
        {
            var result = await klipy.SearchAsync(key.Value, caller.Id.ToString(), query.Value, clampedPage, clampedPerPage, ct);
            return TypedResults.Ok(result);
        }
        catch (KlipyUnavailableException)
        {
            return TypedResults.Problem(new ProblemDetails { Status = StatusCodes.Status502BadGateway, Title = GifAccess.UpstreamErrorTitle });
        }
    }
}
