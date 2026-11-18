using Meshstead.Connections;

namespace Meshstead.Core.Tests.Connections;

/// <summary>
/// What a tool is handed for a connection (HA-first plan, Tasks T2 and H1): its id and its origin's canonical text, which an every-time
/// approval is keyed by (<c>ha-every:{connectionId}|{origin}|{domain}</c>). The client's base address is not that text.
/// </summary>
public class ConnectionUseTests
{
    [Fact]
    public void a_connection_use_carries_its_id_and_its_canonical_origin_which_the_base_address_does_not_spell()
    {
        Origin.TryParse("http://10.0.0.20", out var origin).ShouldBeTrue();
        var id = Guid.NewGuid();

        using var use = new ConnectionUse { ConnectionId = id, Origin = origin.ToString(), Http = new HttpClient { BaseAddress = new Uri(origin.ToString()) } };

        use.ConnectionId.ShouldBe(id);
        use.Origin.ShouldBe("http://10.0.0.20:80");
        use.Http.BaseAddress!.ToString().ShouldBe("http://10.0.0.20/");
    }
}
