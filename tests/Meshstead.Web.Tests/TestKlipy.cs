using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests;

public sealed record KlipyCall(string Kind, string AppKey, string CustomerId, string? Query, int Page, int PerPage);

public sealed class TestKlipy : IKlipyClient
{
    public GifPage TrendingPage { get; set; } = new(
        [
            new GifItem(
                "gif-1",
                "Happy Dance",
                "https://static.klipy.com/happy-dance.gif",
                "https://static.klipy.com/happy-dance-sm.gif",
                480,
                360,
                220,
                165),
        ],
        1,
        true);

    public GifPage SearchPage { get; set; } = new(
        [
            new GifItem(
                "gif-2",
                "Thumbs Up",
                "https://media.klipy.com/thumbs-up.gif",
                "https://media.klipy.com/thumbs-up-sm.gif",
                400,
                300,
                200,
                150),
        ],
        1,
        false);

    public bool Unavailable { get; set; }
    public List<KlipyCall> Calls { get; } = [];

    public Task<GifPage> TrendingAsync(string appKey, string customerId, int page, int perPage, CancellationToken ct)
    {
        Calls.Add(new KlipyCall("trending", appKey, customerId, null, page, perPage));
        if (Unavailable) throw new KlipyUnavailableException("Simulated KLIPY outage");
        return Task.FromResult(TrendingPage with { Page = page });
    }

    public Task<GifPage> SearchAsync(string appKey, string customerId, string query, int page, int perPage, CancellationToken ct)
    {
        Calls.Add(new KlipyCall("search", appKey, customerId, query, page, perPage));
        if (Unavailable) throw new KlipyUnavailableException("Simulated KLIPY outage");
        return Task.FromResult(SearchPage with { Page = page });
    }

    public void Reset()
    {
        Unavailable = false;
        Calls.Clear();
    }
}
