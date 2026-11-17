using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// A GET reads: no GET chain of the app is transactional, so none commits its session or flushes the outbox. A chain becomes
/// transactional by what it touches (<c>AutoApplyTransactions</c> takes an <c>IDocumentSession</c> or a Marten <c>[Entity]</c> load as a
/// persistence dependency), not by asking, so a read that loads with <c>[Entity]</c> says <c>[NonTransactional]</c> (skill
/// wolverine-http-fundamentals, "QUERY and transactional middleware": a read made transactional is "a footgun to avoid").
/// </summary>
[Collection("meshstead")]
public class ReadChainTests(MeshsteadFixture f)
{
    private List<HttpChain> Chains() => f.Host.Services.GetServices<EndpointDataSource>()
        .SelectMany(s => s.Endpoints)
        .Select(e => e.Metadata.GetMetadata<HttpChain>())
        .OfType<HttpChain>()
        .Distinct()
        .ToList();

    [Fact]
    public void no_get_chain_is_transactional()
    {
        var chains = Chains();
        var gets = chains.Where(c => c.HttpMethods.Contains("GET")).ToList();
        gets.Count.ShouldBeGreaterThan(20, "control: the GET chains were found");
        chains.ShouldContain(c => c.IsTransactional, "control: the check sees a transactional chain (every write is one)");

        gets.Where(c => c.IsTransactional).Select(c => c.RoutePattern!.RawText).Order(StringComparer.Ordinal).ToList()
            .ShouldBeEmpty("these GET chains commit their session and flush the outbox; mark them [NonTransactional]:\n");
    }
}
