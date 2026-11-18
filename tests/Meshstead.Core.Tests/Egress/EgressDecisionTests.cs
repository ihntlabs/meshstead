using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

public class EgressDecisionTests
{
    private static readonly string Person = WorkspaceKey.ForPerson(Guid.Parse("0a000000-0000-0000-0000-000000000001"), "helper");
    private static readonly string Room = WorkspaceKey.ForRoom(Guid.Parse("0e000000-0000-0000-0000-000000000002"));
    private static readonly string Scratch = WorkspaceKey.ForScratch(Guid.Parse("05000000-0000-0000-0000-000000000003"));

    private const string PrivateOn = "private, on";
    private const string SharedOn = "shared, on";
    private const string PrivateOff = "private, off";
    private const string NoWindow = "no window";

    private static EgressPolicy? Window(string window) => window switch
    {
        PrivateOn => new(OrgOn: true, PrivateRoom: true, RoomOn: false),
        SharedOn => new(OrgOn: true, PrivateRoom: false, RoomOn: false),
        PrivateOff => new(OrgOn: false, PrivateRoom: true, RoomOn: false),
        _ => null,
    };

    private const bool None = false;
    private const bool Listed = true;

    private const int MaxOpen = 64;

    /// <summary>
    /// One row per rule, each beside the control that differs only in what the rule reads. A scratch key, a room's key and a shared room are
    /// refused whatever else holds; a name carrying a key and the attempt rate are judged before the switch, so a name carrying a key is
    /// never kept under another verdict. The internal destinations set is empty in every row but the last four: there a listed host and
    /// port passes the http and port rules and no other.
    /// </summary>
    public static TheoryData<string, string, string, EgressKind, int, bool, bool, int, bool, EgressRefusal?> Rows => new()
    {
        { "allowed: a person's workspace in a private chat, network on (control)", Person, PrivateOn, EgressKind.Connect, 443, false, false, 0, None, null },
        { "no command running", Person, NoWindow, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.NoCommand },
        { "no command running outranks a name carrying a key", Person, NoWindow, EgressKind.Connect, 443, true, true, 0, None, EgressRefusal.NoCommand },
        { "a name carrying a key", Person, PrivateOn, EgressKind.Connect, 443, true, false, 0, None, EgressRefusal.CarriesKey },
        { "a name carrying a key, with network off", Person, PrivateOff, EgressKind.Connect, 443, true, false, 0, None, EgressRefusal.CarriesKey },
        { "over the attempt rate", Person, PrivateOn, EgressKind.Connect, 443, false, true, 0, None, EgressRefusal.TooFast },
        { "workspace network off for the org", Person, PrivateOff, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.Off },
        { "a scratch run's workspace, network on", Scratch, PrivateOn, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.Off },
        { "a person's workspace serving a shared room", Person, SharedOn, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.SharedRoom },
        { "a room's workspace, whatever its window says", Room, PrivateOn, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.SharedRoom },
        { "plain http", Person, PrivateOn, EgressKind.Http, 80, false, false, 0, None, EgressRefusal.HttpNotOpen },
        { "CONNECT to port 80", Person, PrivateOn, EgressKind.Connect, 80, false, false, 0, None, EgressRefusal.Port },
        { "CONNECT to port 22", Person, PrivateOn, EgressKind.Connect, 22, false, false, 0, None, EgressRefusal.Port },
        { "the 65th open connection", Person, PrivateOn, EgressKind.Connect, 443, false, false, 64, None, EgressRefusal.TooMany },
        { "the 64th open connection (control)", Person, PrivateOn, EgressKind.Connect, 443, false, false, 63, None, null },
        { "a listed internal destination on its own port", Person, PrivateOn, EgressKind.Connect, 8123, false, false, 0, Listed, null },
        { "a listed internal destination with network off", Person, PrivateOff, EgressKind.Connect, 8123, false, false, 0, Listed, EgressRefusal.Off },
        { "a listed internal destination in a shared room", Person, SharedOn, EgressKind.Connect, 8123, false, false, 0, Listed, EgressRefusal.SharedRoom },
        { "a listed internal destination with 64 open", Person, PrivateOn, EgressKind.Connect, 8123, false, false, 64, Listed, EgressRefusal.TooMany },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void each_rule_refuses_its_case_and_nothing_else(string row, string key, string window, EgressKind kind, int port, bool carriesKey,
        bool overRate, int openNow, bool listed, EgressRefusal? expected)
    {
        var host = listed ? "ha.test" : "pypi.test";
        IReadOnlySet<(string Host, int Port)> internalDestinations = listed ? new HashSet<(string, int)> { ("ha.test", 8123) } : new HashSet<(string, int)>();
        var answer = EgressDecision.Decide(new EgressAsk(key, kind, host, port, carriesKey, overRate, openNow), Window(window), MaxOpen, internalDestinations);

        (answer?.Refused).ShouldBe(expected, row);
        // The figure each refusal names: the port, and the open limit.
        if (expected == EgressRefusal.Port) answer!.Figure.ShouldBe(port, row);
        if (expected == EgressRefusal.TooMany) answer!.Figure.ShouldBe(MaxOpen, row);
    }
}
