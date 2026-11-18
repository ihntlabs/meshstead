using System.Net;
using System.Reflection;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Network;

/// <summary>
/// An internal destination and its audit row as they are built: the host as the connector compares it, and a pin that is only ever
/// what <see cref="Reach.Classify"/> passed as internal (a literal address pinned to itself).
/// </summary>
public class InternalDestinationRecordTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid Admin = Guid.NewGuid();
    private static readonly DateTimeOffset At = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    /// <summary>What the classifier passes as internal for these addresses, with no floor configured; a test fails if it refuses them.</summary>
    private static ReachVerdict.Internal Internal(string addresses) =>
        Reach.Classify(false, [.. addresses.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(IPAddress.Parse)], GuardFloor.None)
            .ShouldBeOfType<ReachVerdict.Internal>();

    [Theory]
    [InlineData("10.0.0.20", "10.0.0.20", "10.0.0.20")]
    [InlineData("0x0a.0.0.20", "10.0.0.20", "10.0.0.20")]
    [InlineData("167772180", "10.0.0.20", "10.0.0.20")]
    [InlineData("HA.Example.LAN.", "10.0.0.20", "ha.example.lan")]
    [InlineData("[fd00::5]", "fd00::5", "fd00::5")]
    [InlineData("FD00:0:0::5", "fd00::5", "fd00::5")]
    public void an_entry_records_the_host_as_the_connector_compares_it(string typed, string pinned, string recorded)
    {
        // Given a host as typed; When an entry is built for it
        var entry = InternalDestination.Of(Org, typed, 8123, Internal(pinned), Admin, At);

        // Then its host is the normal form, which is what a lookup matches
        entry.Host.ShouldBe(recorded);
        entry.Host.ShouldBe(GuardedConnector.NormaliseHost(typed));
    }

    [Fact]
    public void an_entry_pins_what_the_classifier_passed_in_standard_form()
    {
        // Given a name that answered an address twice, once IPv4-mapped, and a unique-local one
        var entry = InternalDestination.Of(Org, "ha.lan", 8123, Internal("::ffff:10.0.0.20 10.0.0.20 FD00::0:5"), Admin, At, fromThread: Admin);

        // Then
        entry.Addresses.ShouldBe(["10.0.0.20", "fd00::5"]);
        (entry.OrgId, entry.Port, entry.AllowedBy, entry.AllowedAt, entry.FromThread).ShouldBe((Org, 8123, Admin, At, (Guid?)Admin));
        entry.Id.ShouldNotBe(Guid.Empty);
        InternalDestination.Of(Org, "ha.lan", 8123, Internal("10.0.0.20"), Admin, At).Id.ShouldNotBe(entry.Id);
    }

    [Theory]
    // The controls: a literal pinned to itself, in any spelling of it, and a name pinned to what it answered.
    [InlineData("10.0.0.20", "10.0.0.20", true)]
    [InlineData("0x0a.0.0.20", "10.0.0.20", true)]
    [InlineData("::ffff:10.0.0.20", "10.0.0.20", true)]
    [InlineData("fd00::5", "fd00::5", true)]
    [InlineData("ha.lan", "10.0.0.21 10.0.0.22", true)]
    // A literal pinned to another address, or to itself and another, is refused.
    [InlineData("10.0.0.20", "10.0.0.21", false)]
    [InlineData("10.0.0.20", "10.0.0.20 10.0.0.21", false)]
    [InlineData("10.0.0.20", "10.0.0.21 10.0.0.20", false)]
    [InlineData("167772180", "10.0.0.21", false)]
    [InlineData("fd00::5", "fd00::6", false)]
    [InlineData("fd00::5", "10.0.0.20", false)]
    public void a_literal_address_is_pinned_to_itself_and_nothing_else(string host, string pinned, bool built)
    {
        var build = () => InternalDestination.Of(Org, host, 8123, Internal(pinned), Admin, At);

        if (built) build().Addresses.ShouldBe(pinned.Split(' '));
        else Should.Throw<ArgumentException>(build);
    }

    [Fact]
    public void only_the_classifier_makes_an_internal_verdict()
    {
        // An entry takes a ReachVerdict.Internal, so a floor or public address could be pinned only if something outside the
        // classifier could make one. It has no constructor outside Meshstead.Tools, and Classify gives no Internal for those addresses.
        typeof(ReachVerdict.Internal).GetConstructors(BindingFlags.Public | BindingFlags.Instance).ShouldBeEmpty();
        typeof(ReachVerdict.Internal).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(c => c.IsFamily || c.IsFamilyOrAssembly).ShouldBeEmpty("a derived type could reach a protected constructor");
        typeof(ReachVerdict.Internal).IsSealed.ShouldBeTrue();
        Reach.Classify(false, [IPAddress.Loopback], GuardFloor.None).ShouldNotBeOfType<ReachVerdict.Internal>();
        Reach.Classify(false, [IPAddress.Parse("93.184.216.34")], GuardFloor.None).ShouldNotBeOfType<ReachVerdict.Internal>();
    }

    [Theory]
    [InlineData("", 8123)]
    [InlineData(" ", 8123)]
    [InlineData("10.0.0.20", 0)]
    [InlineData("10.0.0.20", 65536)]
    [InlineData("10.0.0.20", -1)]
    public void an_entry_needs_a_host_and_a_port(string host, int port) =>
        Should.Throw<ArgumentException>(() => InternalDestination.Of(Org, host, port, Internal("10.0.0.20"), Admin, At));

    [Fact]
    public void an_audit_row_says_who_did_what_to_which_host_and_port()
    {
        var row = DestinationAudit.Of(Org, DestinationAuditKind.Removed, Admin, "10.0.0.20", 8123, At);

        (row.OrgId, row.Kind, row.Actor, row.Host, row.Port, row.At).ShouldBe((Org, DestinationAuditKind.Removed, Admin, "10.0.0.20", 8123, At));
        row.Id.ShouldNotBe(Guid.Empty);
    }
}
