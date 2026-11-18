using System.Net;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Network;

/// <summary>An internal destination and its audit row as they are built: the host as the connector compares it, the pin in standard form.</summary>
public class InternalDestinationRecordTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid Admin = Guid.NewGuid();
    private static readonly DateTimeOffset At = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("10.0.0.20", "10.0.0.20")]
    [InlineData("0x0a.0.0.20", "10.0.0.20")]
    [InlineData("167772180", "10.0.0.20")]
    [InlineData("HA.Example.LAN.", "ha.example.lan")]
    [InlineData("[fd00::5]", "fd00::5")]
    [InlineData("FD00:0:0::5", "fd00::5")]
    public void an_entry_records_the_host_as_the_connector_compares_it(string typed, string recorded)
    {
        // Given a host as typed; When an entry is built for it
        var entry = InternalDestination.Of(Org, typed, 8123, [IPAddress.Parse("10.0.0.20")], Admin, At);

        // Then its host is the normal form, which is what a lookup matches
        entry.Host.ShouldBe(recorded);
        entry.Host.ShouldBe(GuardedConnector.NormaliseHost(typed));
    }

    [Fact]
    public void an_entry_pins_each_address_once_in_standard_form()
    {
        // Given a name that answered an address twice, once IPv4-mapped, and a unique-local one
        var entry = InternalDestination.Of(Org, "ha.lan", 8123,
            [IPAddress.Parse("::ffff:10.0.0.20"), IPAddress.Parse("10.0.0.20"), IPAddress.Parse("FD00::0:5")], Admin, At, fromThread: Admin);

        // Then
        entry.Addresses.ShouldBe(["10.0.0.20", "fd00::5"]);
        (entry.OrgId, entry.Port, entry.AllowedBy, entry.AllowedAt, entry.FromThread).ShouldBe((Org, 8123, Admin, At, (Guid?)Admin));
        entry.Id.ShouldNotBe(Guid.Empty);
        InternalDestination.Of(Org, "ha.lan", 8123, [IPAddress.Parse("10.0.0.20")], Admin, At).Id.ShouldNotBe(entry.Id);
    }

    [Theory]
    [InlineData("", 8123, "10.0.0.20")]
    [InlineData(" ", 8123, "10.0.0.20")]
    [InlineData("10.0.0.20", 0, "10.0.0.20")]
    [InlineData("10.0.0.20", 65536, "10.0.0.20")]
    [InlineData("10.0.0.20", -1, "10.0.0.20")]
    [InlineData("10.0.0.20", 8123, "")]
    public void an_entry_needs_a_host_a_port_and_an_address(string host, int port, string addresses)
    {
        IPAddress[] pinned = [.. addresses.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(IPAddress.Parse)];

        Should.Throw<ArgumentException>(() => InternalDestination.Of(Org, host, port, pinned, Admin, At));
    }

    [Fact]
    public void an_audit_row_says_who_did_what_to_which_host_and_port()
    {
        var row = DestinationAudit.Of(Org, DestinationAuditKind.Removed, Admin, "10.0.0.20", 8123, At);

        (row.OrgId, row.Kind, row.Actor, row.Host, row.Port, row.At).ShouldBe((Org, DestinationAuditKind.Removed, Admin, "10.0.0.20", 8123, At));
        row.Id.ShouldNotBe(Guid.Empty);
    }
}
