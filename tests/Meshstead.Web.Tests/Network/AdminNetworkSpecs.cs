using System.Net;
using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Tests.Specs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Network;

/// <summary>
/// Admin → Network (HA-first plan, Task N1): an admin lists the org's internal destinations and removes one. Nothing in the product
/// writes an entry yet (the connect card does, from T5), so they are stored here as that writer will build them. Each rule is proved
/// through the real routes and the real store: the list is the caller's org's alone, only an admin reads or removes, and a removal
/// takes the entry away, leaves a "Removed" audit row, and is seen at once by the reader a connector will ask at each request.
/// </summary>
[BobcatFeature("Admin → Network")]
public class AdminNetworkSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    /// <summary>The body of a 404 whose problem is <see cref="Refusals.NotFound"/>: the same bytes whatever was asked for.</summary>
    private const string TheFixedNotFound = """{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.5","title":"Not Found","status":404}""";

    private Guid _admin, _otherAdmin, _member, _org;

    /// <summary>The ids of the entries a Given stored, by "host:port".</summary>
    private readonly Dictionary<string, Guid> _entries = [];

    private DateTimeOffset _before, _after;

    // ---------------------------------------------------------------- What the admin sees

    /// <summary>
    /// The list is the org's own entries by host and then port (not the order they were stored in), each with its host (a name, as it
    /// was allowed, not what it answered), port, pinned addresses, who allowed it (a display name) and when. A person who has since gone is "Someone".
    /// </summary>
    [BobcatSpec]
    public async Task an_admin_lists_the_orgs_destinations_by_host_and_port_with_who_allowed_each_and_when()
    {
        // Given an org with an admin, another admin and a member
        await AnOrgWithTwoAdminsAndAMember();
        // And the org allowed three addresses, stored out of order, by each admin and by someone who has since gone
        await TheOrgAllowed("10.0.0.30:8123", "the admin");
        await TheOrgAllowed("10.0.0.20:8124", "the other admin");
        await TheOrgAllowed("10.0.0.20:8123", "someone who has gone");
        // And a name, ha.lan, which answered 10.0.0.40 when it was allowed
        await TheOrgAllowedTheName("ha.lan:8080", "10.0.0.40", "the admin");

        // When the admin lists the network
        await TheAdminListsTheNetwork();

        // Then the three entries are listed by host and then port, each with who allowed it and its pinned address
        TheListIs("10.0.0.20:8123 allowed by Someone pinned to 10.0.0.20 | 10.0.0.20:8124 allowed by Other admin pinned to 10.0.0.20 | " +
                  "10.0.0.30:8123 allowed by Admin pinned to 10.0.0.30 | ha.lan:8080 allowed by Admin pinned to 10.0.0.40");
        // And each carries the id of its stored entry and the time it was allowed
        TheListCarriesEachEntrysIdAndTime();
    }

    /// <summary>Another org's entries are not the caller's to see, at any host or port, and an org with none lists an empty list.</summary>
    [BobcatSpec]
    public async Task an_admin_never_lists_another_orgs_destination()
    {
        // Given an org with an admin and a member, which allowed one address
        await AnOrgWithTwoAdminsAndAMember();
        await TheOrgAllowed("10.0.0.20:8123", "the admin");
        // And another org that allowed one address at another host and one at the same host and port
        await AnotherOrgAllowed("10.0.0.99:8123");
        await AnotherOrgAllowed("10.0.0.20:8123");

        // When the admin lists the network
        await TheAdminListsTheNetwork();

        // Then only the org's own entry is listed
        TheListIs("10.0.0.20:8123 allowed by Admin pinned to 10.0.0.20");
        // And it is the org's own entry, not the other org's at the same host and port
        TheListHasTheIdOf("10.0.0.20:8123");
    }

    /// <summary>A person of another org is no one the org's admin is told about: an entry allowed by one is shown as "Someone".</summary>
    [BobcatSpec]
    public async Task an_entry_allowed_by_a_person_of_another_org_names_no_one()
    {
        // Given an org with two admins and a member
        await AnOrgWithTwoAdminsAndAMember();
        // And the org's entry was allowed by a person who belongs to another org
        await TheOrgAllowed("10.0.0.20:8123", "a person of another org");

        // When the admin lists the network
        await TheAdminListsTheNetwork();

        // Then the entry is shown as allowed by Someone, not by that person's name
        TheListIs("10.0.0.20:8123 allowed by Someone pinned to 10.0.0.20");
    }

    /// <summary>A member is refused the list before the endpoint runs, with the fixed refusal and no entry in it.</summary>
    [BobcatSpec]
    public async Task a_member_cannot_list_the_orgs_destinations()
    {
        // Given an org with an admin and a member, which allowed one address
        await AnOrgWithTwoAdminsAndAMember();
        await TheOrgAllowed("10.0.0.20:8123", "the admin");

        // When the member asks for the network
        await AMemberAsksForTheNetwork();

        // Then the refusal names no address
        await TheAnswerNamesNoAddress();
    }

    // ---------------------------------------------------------------- Remove

    /// <summary>
    /// A removal takes exactly that entry away and leaves one "Removed" audit row (who, which host and port, when); the org's other
    /// entries stay, and the reader a connection is checked against no longer finds it, so the very next request is refused.
    /// </summary>
    [BobcatSpec]
    public async Task removing_a_destination_deletes_that_entry_alone_and_writes_one_removed_audit_row()
    {
        // Given an org with two admins and a member, which allowed three addresses
        await AnOrgWithTwoAdminsAndAMember();
        await TheOrgAllowed("10.0.0.20:8123", "the admin");
        await TheOrgAllowed("10.0.0.20:8124", "the admin");
        await TheOrgAllowed("10.0.0.30:8123", "the other admin");

        // When the other admin removes 10.0.0.20:8123
        await TheOtherAdminRemoves("10.0.0.20:8123");

        // Then the entry is gone, and the other two stay
        await TheOrgsEntriesAre("10.0.0.20:8124, 10.0.0.30:8123");
        // And the reader a connector will ask finds nothing at 10.0.0.20:8123
        await TheConnectorsReaderFindsNothingAt("10.0.0.20", 8123);
        // And exactly one audit row says the other admin removed 10.0.0.20:8123, at the time of the request
        await TheAuditIsExactlyOneRemovedRowBy("the other admin", "10.0.0.20", 8123);
    }

    /// <summary>A member cannot remove an entry: it is refused before the endpoint runs, and nothing changes, not even an audit row.</summary>
    [BobcatSpec]
    public async Task a_member_cannot_remove_a_destination()
    {
        // Given an org with an admin and a member, which allowed one address
        await AnOrgWithTwoAdminsAndAMember();
        await TheOrgAllowed("10.0.0.20:8123", "the admin");

        // When the member tries to remove it
        await AMemberTriesToRemove("10.0.0.20:8123");

        // Then the entry is still there
        await TheOrgsEntriesAre("10.0.0.20:8123");
        // And no audit row was written
        await NoAuditRowWasWritten();
    }

    /// <summary>
    /// An entry of another org, and an id that names nothing, are the same fixed 404: its bytes are the same, so the answer does not say
    /// which ids exist. Nothing changes: the other org's entry stays and no audit row is written for either org.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | target             |
        | another org's      |
        | an id of no entry  |
        """)]
    public async Task removing_an_entry_the_org_does_not_have_is_the_same_404_and_changes_nothing(string target)
    {
        // Given an org with an admin and a member, which allowed one address
        await AnOrgWithTwoAdminsAndAMember();
        await TheOrgAllowed("10.0.0.20:8123", "the admin");
        // And another org that allowed one address
        await AnotherOrgAllowed("10.0.0.99:8123");

        // When the admin tries to remove {target}
        await TheAdminTriesToRemoveAnEntryOf(target);

        // Then the answer is the fixed 404, whose body names nothing
        await TheAnswerIsTheFixedNotFound();
        // And the org's entry is still there
        await TheOrgsEntriesAre("10.0.0.20:8123");
        // And the other org's entry is still there
        await TheOtherOrgsEntriesAre("10.0.0.99:8123");
        // And no audit row was written
        await NoAuditRowWasWritten();
    }

    // ---------------------------------------------------------------- Steps: Given

    [Given("an org with an admin, another admin and a member")]
    public async Task AnOrgWithTwoAdminsAndAMember()
    {
        _admin = (await F.SetupOrgAsync("Admin")).PersonId;
        _otherAdmin = (await F.AddPersonAsync(_admin, "Other admin", OrgRole.Admin)).PersonId;
        _member = (await F.AddPersonAsync(_admin, "Member")).PersonId;
        await using var q = F.Query();
        _org = (await q.LoadAsync<Person>(_admin)).ShouldNotBeNull().OrgId;
    }

    /// <summary>
    /// The org allowed <paramref name="address"/> ("host:port", a literal address, pinned to itself) as the connect card will record it:
    /// by <paramref name="by"/> ("the admin", "the other admin", or "someone who has gone": a person who is in no org now).
    /// </summary>
    [Given("the org allowed {address}, as set by {by}")]
    public async Task TheOrgAllowed(string address, string by)
    {
        var who = by switch
        {
            "the admin" => _admin,
            "the other admin" => _otherAdmin,
            "a person of another org" => await APersonOfAnotherOrgAsync(),
            _ => Guid.NewGuid(),
        };
        _entries[address] = await StoreAsync(Entry(_org, address, who));
    }

    /// <summary>The org allowed the name in <paramref name="address"/> ("name:port"), which answered <paramref name="pin"/> then.</summary>
    [Given("the org allowed the name {address}, which answered {pin}, as set by {by}")]
    public async Task TheOrgAllowedTheName(string address, string pin, string by) =>
        _entries[address] = await StoreAsync(Entry(_org, address, by == "the admin" ? _admin : _otherAdmin, pin));

    [Given("another org allowed {address}")]
    public async Task AnotherOrgAllowed(string address) => _otherOrgsEntries[address] = await StoreAsync(Entry(_otherOrg, address, Guid.NewGuid()));

    /// <summary>The ids of the entries another org was given, by "host:port"; the org has no people in this spec, as it has none that matter.</summary>
    private readonly Dictionary<string, Guid> _otherOrgsEntries = [];

    private readonly Guid _otherOrg = Guid.NewGuid();

    // ---------------------------------------------------------------- Steps: When

    [When("the admin lists the network")]
    public Task TheAdminListsTheNetwork() => WhenRequested("the admin lists the network", _admin, s => s.Get.Url("/api/admin/network"), answers: 200);

    [When("a member asks for the network")]
    public Task AMemberAsksForTheNetwork() => WhenRequested("a member asks for the network", _member, s => s.Get.Url("/api/admin/network"), answers: 403);

    [When("the other admin removes {address}")]
    public Task TheOtherAdminRemoves(string address) =>
        Removing("the other admin removes an entry", _otherAdmin, _entries[address], answers: 204);

    [When("a member tries to remove {address}")]
    public Task AMemberTriesToRemove(string address) =>
        Removing("a member tries to remove an entry", _member, _entries[address], answers: 403);

    [When("the admin tries to remove an entry of {target}")]
    public Task TheAdminTriesToRemoveAnEntryOf(string target) =>
        Removing("the admin tries to remove an entry the org does not have", _admin,
            target.StartsWith("another") ? _otherOrgsEntries.Values.Single() : Guid.NewGuid(), answers: 404);

    private async Task Removing(string description, Guid person, Guid id, int answers)
    {
        _before = F.Clock.GetUtcNow();
        await WhenRequested(description, person, s => s.Delete.Url($"/api/admin/network/{id}"), answers);
        _after = F.Clock.GetUtcNow();
    }

    // ---------------------------------------------------------------- Steps: Then

    [Then("the list is exactly the expected entries")]
    public void TheListIs(string expected) => ThenExactly("listed entries", Listed().Select(Line), expected.Split(" | "));

    [Then("each entry carries the id of its stored entry and the time it was allowed")]
    public void TheListCarriesEachEntrysIdAndTime() =>
        ThenExactly("listed ids and times",
            Listed().Select(e => $"{Key(e)} {e.GetProperty("id").GetGuid()} {e.GetProperty("allowedAt").GetDateTimeOffset():O}"),
            [.. Listed().Select(e => $"{Key(e)} {_entries.GetValueOrDefault(Key(e))} {AllowedAt:O}")]);

    [Then("the listed entry for {address} has the id the org's entry has")]
    public void TheListHasTheIdOf(string address) =>
        ClaimEqual("listed id", Listed().Single().GetProperty("id").GetGuid(), _entries[address]);

    [Then("the refusal names no address")]
    public async Task TheAnswerNamesNoAddress()
    {
        var body = await Answered.ShouldNotBeNull().ReadAsTextAsync();
        ThenNone("addresses in the refusal", _entries.Keys.Where(a => body.Contains(a.Split(':')[0])));
    }

    [Then("the answer is the fixed 404")]
    public async Task TheAnswerIsTheFixedNotFound() =>
        ClaimEqual("answer body", await Answered.ShouldNotBeNull().ReadAsTextAsync(), TheFixedNotFound);

    [Then("the org's entries are exactly {addresses}")]
    public async Task TheOrgsEntriesAre(string addresses) =>
        ThenExactly("the org's stored entries", (await StoredAsync(_org)).Select(d => $"{d.Host}:{d.Port}"), addresses.Split(", "));

    [Then("the other org's entries are exactly {addresses}")]
    public async Task TheOtherOrgsEntriesAre(string addresses) =>
        ThenExactly("another org's stored entries", (await StoredAsync(_otherOrg)).Select(d => $"{d.Host}:{d.Port}"), addresses.Split(", "));

    [Then("the reader a connector will ask finds nothing at {host} port {port}")]
    public async Task TheConnectorsReaderFindsNothingAt(string host, int port)
    {
        await using var scope = F.Host.Services.CreateAsyncScope();
        var found = await scope.ServiceProvider.GetRequiredService<InternalDestinations>().FindAsync(new OrgId(_org), host, port, default);
        Claim(found is null, $"{host}:{port} is still found");
    }

    [Then("one audit row says {by} removed {host} port {port}")]
    public async Task TheAuditIsExactlyOneRemovedRowBy(string by, string host, int port)
    {
        var audits = await AuditAsync();
        ThenExactly("audit rows", audits.Select(a => $"{a.Kind} {a.Actor} {a.Host}:{a.Port} in org {a.OrgId}"),
            $"{DestinationAuditKind.Removed} {(by == "the admin" ? _admin : _otherAdmin)} {host}:{port} in org {_org}");
        foreach (var a in audits)
            Claim(a.At >= _before && a.At <= _after, $"the row is stamped {a.At}, outside the request ({_before} to {_after})");
    }

    [Then("no audit row was written")]
    public async Task NoAuditRowWasWritten() =>
        ThenNone("audit rows", (await AuditAsync()).Select(a => $"{a.Kind} {a.Host}:{a.Port}"));

    // ---------------------------------------------------------------- Mechanics

    /// <summary>When every entry here was allowed: fixed, so the list can be held to it.</summary>
    private static readonly DateTimeOffset AllowedAt = new(2026, 11, 18, 9, 30, 0, TimeSpan.Zero);

    /// <summary>An entry as the connect card will build one: a literal address pinned to itself, or a name pinned to <paramref name="pin"/>.</summary>
    private static InternalDestination Entry(Guid org, string address, Guid allowedBy, string? pin = null)
    {
        var (host, port) = (address.Split(':')[0], int.Parse(address.Split(':')[1]));
        var internalAddress = Reach.Classify(false, [IPAddress.Parse(pin ?? host)], GuardFloor.None).ShouldBeOfType<ReachVerdict.Internal>();
        return InternalDestination.Of(org, host, port, internalAddress, allowedBy, AllowedAt);
    }

    /// <summary>A person who belongs to another org, stored as the org's own people are.</summary>
    private async Task<Guid> APersonOfAnotherOrgAsync()
    {
        var person = new Person { Id = Guid.NewGuid(), OrgId = _otherOrg, DisplayName = "Person elsewhere", Role = OrgRole.Admin, CreatedAt = AllowedAt };
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Insert(person);
        await session.SaveChangesAsync();
        return person.Id;
    }

    private async Task<Guid> StoreAsync(InternalDestination entry)
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Insert(entry);
        await session.SaveChangesAsync();
        return entry.Id;
    }

    /// <summary>The org's entries as the reader lists them, so the order is the reader's.</summary>
    private async Task<IReadOnlyList<InternalDestination>> StoredAsync(Guid org)
    {
        await using var scope = F.Host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<InternalDestinations>().ListAsync(new OrgId(org), default);
    }

    private async Task<IReadOnlyList<DestinationAudit>> AuditAsync()
    {
        await using var q = F.Query();
        return await q.Query<DestinationAudit>().ToListAsync();
    }

    private List<JsonElement> Listed() =>
        JsonDocument.Parse(Answered.ShouldNotBeNull().ReadAsText()).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    private static string Key(JsonElement e) => $"{e.GetProperty("host").GetString()}:{e.GetProperty("port").GetInt32()}";

    private static string Line(JsonElement e) =>
        $"{e.GetProperty("host").GetString()}:{e.GetProperty("port").GetInt32()} allowed by {e.GetProperty("allowedByName").GetString()} " +
        $"pinned to {string.Join(", ", e.GetProperty("addresses").EnumerateArray().Select(a => a.GetString()))}";
}
