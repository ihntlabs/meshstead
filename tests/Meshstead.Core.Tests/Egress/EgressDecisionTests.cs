using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

public class EgressDecisionTests
{
    private static readonly string Person = WorkspaceKey.ForPerson(Guid.Parse("0a000000-0000-0000-0000-000000000001"), "helper");
    private static readonly string Room = WorkspaceKey.ForRoom(Guid.Parse("0e000000-0000-0000-0000-000000000002"), "helper");
    private static readonly string Mcp = WorkspaceKey.ForMcp(Guid.Parse("0a000000-0000-0000-0000-000000000001"), "sqlite");
    private static readonly string Scratch = WorkspaceKey.ForScratch(Guid.Parse("05000000-0000-0000-0000-000000000003"));

    private const string On = "on";
    private const string Off = "off";
    private const string NoWindow = "no window";

    private static EgressPolicy? Window(string window) => window switch
    {
        On => new(OrgOn: true),
        Off => new(OrgOn: false),
        _ => null,
    };

    private const bool None = false;
    private const bool Listed = true;

    private const int MaxOpen = 64;

    /// <summary>
    /// One row per rule, each beside the control that differs only in what the rule reads. A room's workspace is decided exactly as a
    /// person's: let through when the org's switch is on, refused as off when it is off (one switch for private chats and shared rooms,
    /// owner ruling 2026-11-18). A scratch key is refused whatever else holds; a name carrying a key and the attempt rate are judged before
    /// the switch, so a name carrying a key is never kept under another verdict. The internal destinations set is empty in every row but the
    /// last three: there a listed host and port passes the http and port rules and no other.
    /// </summary>
    public static TheoryData<string, string, string, EgressKind, int, bool, bool, int, bool, EgressRefusal?> Rows => new()
    {
        { "allowed: a person's workspace, network on (control)", Person, On, EgressKind.Connect, 443, false, false, 0, None, null },
        { "allowed: a room's workspace, network on", Room, On, EgressKind.Connect, 443, false, false, 0, None, null },
        { "allowed: an MCP sandbox workspace, network on", Mcp, On, EgressKind.Connect, 443, false, false, 0, None, null },
        { "workspace network off for the org, an MCP sandbox workspace", Mcp, Off, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.Off },
        { "no command running", Person, NoWindow, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.NoCommand },
        { "no command running outranks a name carrying a key", Person, NoWindow, EgressKind.Connect, 443, true, true, 0, None, EgressRefusal.NoCommand },
        { "a name carrying a key", Person, On, EgressKind.Connect, 443, true, false, 0, None, EgressRefusal.CarriesKey },
        { "a name carrying a key, in a room's workspace with network off", Room, Off, EgressKind.Connect, 443, true, false, 0, None, EgressRefusal.CarriesKey },
        { "over the attempt rate, a room's workspace", Room, On, EgressKind.Connect, 443, false, true, 0, None, EgressRefusal.TooFast },
        { "workspace network off for the org", Person, Off, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.Off },
        { "workspace network off for the org, a room's workspace", Room, Off, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.Off },
        { "a scratch run's workspace, network on", Scratch, On, EgressKind.Connect, 443, false, false, 0, None, EgressRefusal.Off },
        { "plain http", Person, On, EgressKind.Http, 80, false, false, 0, None, EgressRefusal.HttpNotOpen },
        { "plain http from a room's workspace", Room, On, EgressKind.Http, 80, false, false, 0, None, EgressRefusal.HttpNotOpen },
        { "CONNECT to port 80", Person, On, EgressKind.Connect, 80, false, false, 0, None, EgressRefusal.Port },
        { "CONNECT to port 22 from a room's workspace", Room, On, EgressKind.Connect, 22, false, false, 0, None, EgressRefusal.Port },
        { "the 65th open connection of a room's workspace", Room, On, EgressKind.Connect, 443, false, false, 64, None, EgressRefusal.TooMany },
        { "the 64th open connection of a room's workspace (control)", Room, On, EgressKind.Connect, 443, false, false, 63, None, null },
        { "a listed internal destination on its own port", Person, On, EgressKind.Connect, 8123, false, false, 0, Listed, null },
        { "a listed internal destination with network off", Person, Off, EgressKind.Connect, 8123, false, false, 0, Listed, EgressRefusal.Off },
        { "a listed internal destination with 64 open", Person, On, EgressKind.Connect, 8123, false, false, 64, Listed, EgressRefusal.TooMany },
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

    [Fact]
    public void mcp_sandbox_workspace_respects_restricted_allowlist()
    {
        var restricted = EgressPolicy.Restricted(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "registry.npmjs.org" });
        var emptyDest = new HashSet<(string, int)>();

        EgressDecision.Decide(new EgressAsk(Mcp, EgressKind.Connect, "registry.npmjs.org", 443, false, false, 0),
            restricted, MaxOpen, emptyDest).ShouldBeNull();
        EgressDecision.Decide(new EgressAsk(Mcp, EgressKind.Connect, "evil.example", 443, false, false, 0),
            restricted, MaxOpen, emptyDest)?.Refused.ShouldBe(EgressRefusal.NotAllowed);
    }
}
