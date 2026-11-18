using System.Net;
using Marten;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Network;

/// <summary>
/// The org's internal destinations as stored (HA-first plan, Task D1): one per org, host and port, and a lookup that finds exactly
/// that host and port in that org, never a neighbour. Nothing writes an entry yet (the connect card does, from T5), so they are
/// seeded here as that writer will build them.
/// </summary>
[Collection("meshstead")]
public class InternalDestinationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly Guid Admin = Guid.NewGuid();
    private static readonly DateTimeOffset At = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    /// <summary>An entry as the connect card will build one: pinned to what the classifier passed as internal.</summary>
    private static InternalDestination Entry(Guid org, string host, int port, params string[] addresses) =>
        InternalDestination.Of(org, host, port,
            Reach.Classify(false, [.. addresses.Select(IPAddress.Parse)], GuardFloor.None).ShouldBeOfType<ReachVerdict.Internal>(), Admin, At);

    private async Task SeedAsync(params InternalDestination[] entries)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Insert(entries);
        await session.SaveChangesAsync();
    }

    private async Task<T> ReadAsync<T>(Func<InternalDestinations, Task<T>> read)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<InternalDestinations>());
    }

    [Fact]
    public async Task two_entries_for_one_host_and_port_are_refused()
    {
        // Given an entry for 10.0.0.20:8123 in an org
        var org = Guid.NewGuid();
        await SeedAsync(Entry(org, "10.0.0.20", 8123, "10.0.0.20"));

        // When another session stores a second entry, a new document, for the same org, host and port
        var second = async () => await SeedAsync(Entry(org, "10.0.0.20", 8123, "10.0.0.20"));

        // Then the unique index refuses it, by its own name, so the writer can answer "someone else was connecting"
        var e = await Should.ThrowAsync<Exception>(second);
        StoreRaces.IsUniqueViolationOn(e, InternalDestinations.UniqueIndex).ShouldBeTrue(e.ToString());

        // And the controls: the same host on another port, and the same host and port in another org, are entries of their own
        await SeedAsync(Entry(org, "10.0.0.20", 8124, "10.0.0.20"), Entry(Guid.NewGuid(), "10.0.0.20", 8123, "10.0.0.20"));
        (await ReadAsync(d => d.ListAsync(new OrgId(org), default))).Select(d => d.Port).ShouldBe([8123, 8124]);
    }

    [Theory]
    // The control: the entry itself, and the same address or name in its other spellings.
    [InlineData("10.0.0.20", 8123, true)]
    [InlineData("0x0a.0.0.20", 8123, true)]
    [InlineData("167772180", 8123, true)]
    [InlineData("012.0.0.20", 8123, true)]
    [InlineData(" 10.0.0.20 ", 8123, true)]
    [InlineData("ha.lan", 8080, true)]
    [InlineData("HA.LAN.", 8080, true)]
    [InlineData("fd00::5", 8123, true)]
    [InlineData("[fd00::5]", 8123, true)]
    [InlineData("FD00:0::5", 8123, true)]
    // Another port of a listed host; a neighbouring address, which only another org lists; an address prefix of the entry's.
    [InlineData("10.0.0.20", 8124, false)]
    [InlineData("10.0.0.20", 80, false)]
    [InlineData("10.0.0.20", 0, false)]
    [InlineData("10.0.0.21", 8123, false)]
    [InlineData("10.0.0.2", 8123, false)]
    [InlineData("fd00::5", 8124, false)]
    // A name entry is the name, never what it answered; an address is its own entry, never a name that answers it.
    [InlineData("10.0.0.30", 8080, false)]
    [InlineData("ha.lan", 8123, false)]
    [InlineData("ha.lan.evil.example", 8080, false)]
    [InlineData("evil.ha.lan", 8080, false)]
    [InlineData("ha", 8080, false)]
    // Text that is not one host: user-info, a port in the host, a path, a list, an IPv6 form of the IPv4 address.
    [InlineData("user@10.0.0.20", 8123, false)]
    [InlineData("10.0.0.20@evil.example", 8123, false)]
    [InlineData("10.0.0.20:8123", 8123, false)]
    [InlineData("10.0.0.20/api", 8123, false)]
    [InlineData("10.0.0.20,10.0.0.21", 8123, false)]
    [InlineData("[::ffff:10.0.0.20]", 8123, false)]
    [InlineData("", 8123, false)]
    // A numeric IPv6 zone is kept in the normal form, so a zoned host is not the unzoned entry. A zone by interface name
    // (fd00::5%eth0) depends on the machine: where the name is unknown, .NET drops it, and the lookup finds the fd00::5 entry.
    // That is no escalation: the same address and port, and the connector refuses any zoned address when it dials.
    [InlineData("fd00::5%2", 8123, false)]
    public async Task a_lookup_finds_only_its_exact_host_and_port(string host, int port, bool found)
    {
        // Given three entries in one org (two addresses and a name, as T5 will record them) and, in another org, entries for
        // the neighbouring ports and address
        var org = Guid.NewGuid();
        await SeedAsync(
            Entry(org, "10.0.0.20", 8123, "10.0.0.20"),
            Entry(org, "ha.lan", 8080, "10.0.0.30"),
            Entry(org, "fd00::5", 8123, "fd00::5"),
            Entry(Guid.NewGuid(), "10.0.0.20", 8124, "10.0.0.20"),
            Entry(Guid.NewGuid(), "10.0.0.21", 8123, "10.0.0.21"));

        // When the org looks the host and port up
        var entry = await ReadAsync(d => d.FindAsync(new OrgId(org), host, port, default));

        // Then it finds the one entry, or nothing
        if (!found)
        {
            entry.ShouldBeNull();
            return;
        }
        entry.ShouldNotBeNull();
        entry.OrgId.ShouldBe(org);
        entry.Port.ShouldBe(port);
        entry.Host.ShouldBe(GuardedConnector.NormaliseHost(host));
    }

    [Fact]
    public async Task another_orgs_entry_is_never_found()
    {
        // Given an entry in one org
        var org = Guid.NewGuid();
        var other = Guid.NewGuid();
        await SeedAsync(Entry(org, "10.0.0.20", 8123, "10.0.0.20"));

        // When another org looks the same host and port up, and lists its own
        // Then it finds nothing; the control: the org itself finds it
        (await ReadAsync(d => d.FindAsync(new OrgId(other), "10.0.0.20", 8123, default))).ShouldBeNull();
        (await ReadAsync(d => d.ListAsync(new OrgId(other), default))).ShouldBeEmpty();
        (await ReadAsync(d => d.FindAsync(new OrgId(org), "10.0.0.20", 8123, default))).ShouldNotBeNull();
    }

    [Fact]
    public async Task the_list_is_the_orgs_own_by_host_and_port()
    {
        // Given entries seeded out of order, and one in another org
        var org = Guid.NewGuid();
        await SeedAsync(
            Entry(org, "nas.lan", 5000, "10.0.0.40"),
            Entry(org, "10.0.0.20", 8124, "10.0.0.20"),
            Entry(Guid.NewGuid(), "10.0.0.1", 1, "10.0.0.1"),
            Entry(org, "10.0.0.20", 8123, "10.0.0.20"),
            Entry(org, "fd00::5", 8123, "fd00::5"));

        // When the org's entries are listed
        var list = await ReadAsync(d => d.ListAsync(new OrgId(org), default));

        // Then they are its own, by host (ordinal) and port, each with its pinned addresses as stored
        list.Select(d => $"{d.Host}:{d.Port}").ShouldBe(["10.0.0.20:8123", "10.0.0.20:8124", "fd00::5:8123", "nas.lan:5000"]);
        list.Single(d => d.Host == "nas.lan").Addresses.ShouldBe(["10.0.0.40"]);
    }
}
