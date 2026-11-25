using System.Runtime.Versioning;
using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Connections;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Tests.Leak;
using Meshstead.Web.Tests.Specs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// A person's connection and its secret, through the real store and the real Marten documents (HA-first plan, Task T2): what is
/// recorded, that the secret is sealed so only the connection it was sealed for opens it, that one person has one connection of a kind,
/// that removal and a failed removal leave nothing half done, and that every secret the store holds is one the install will not send out
/// in an address. The secret is in no table, log or span but its sealed blob. The tokens are made up and shaped like no well-known key.
/// </summary>
[BobcatFeature("A person's connection")]
[UnsupportedOSPlatform("windows")]
public class ConnectionSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    /// <summary>A made-up token, shaped like no well-known key.</summary>
    private const string Token = "ztk-PLAIN-connection-7Qf2Lm9XaB4cD8eG1hJ5";

    /// <summary>Another made-up token.</summary>
    private const string AnotherToken = "ztk-PLAIN-connection-Zy9Xw8Vu7Ts6Rq5Po4Nm";

    /// <summary>Another member's made-up token.</summary>
    private const string OtherMembersToken = "ztk-PLAIN-other-members-7Qf2Lm9XaB4c";

    private const string FetchRefusal = "web_fetch won't fetch an address that carries something shaped like a key or token.";

    private const string Lan = "http://10.0.0.20:8123";

    private readonly Guid _org = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _otherMember = Guid.NewGuid();
    private readonly TestAddressKind _address = new();
    private readonly TestCatalogKind _catalog = new();

    private Exception? _refusal;
    private bool? _removed;
    private string? _opened;
    private string? _before;
    private string? _beforeBlobs;
    private CommitHold? _held;
    private Family _people = null!;

    private OrgId Org => new(_org);

    private static Origin OriginOf(string text)
    {
        Meshstead.Connections.Origin.TryParse(text, out var origin).ShouldBeTrue(text);
        return origin;
    }

    // ---------------------------------------------------------------- What is recorded

    /// <summary>
    /// The token is not in a document, an event, an envelope or a log line: only in the sealed blob, which holds it encrypted, and it opens
    /// for the connection it was sealed for, which records where it may go. (Saving makes no span; the scan reads spans, and the first
    /// endpoint to connect asserts on them.)
    /// </summary>
    [BobcatSpec]
    public async Task a_connected_secret_is_in_no_table_or_log_of_the_install()
    {
        // Given a member with no connection
        await AMemberWithNoConnections();

        // When the member connects an address service at an address on the local network
        await TheMemberConnectsTheAddressServiceAt(Lan);

        // Then the token is held in no column of any table and no log entry of the install
        await TheTokenIsNowhereInTheInstall();
        // And the connection did save: exactly one, recorded under the kind, the account and that one origin
        TheSaveWasNotRefused();
        await TheMemberHasOneConnectionOfKindWithAccountAt("test_address", "Home", Lan);
        // And its secret opens to the token the member gave
        await TheMembersSecretOpensTo(Token);
    }

    /// <summary>A catalog kind's hosts are the only places its secret may go: https, port 443, each once, in a fixed order.</summary>
    [BobcatSpec]
    public async Task a_catalog_kinds_secret_may_go_only_to_https_port_443_of_each_of_its_hosts()
    {
        // Given a member with no connection
        await AMemberWithNoConnections();

        // When the member connects a catalog service whose hosts are named twice and out of order
        await TheMemberConnectsACatalogServiceWithHosts("b.catalog.example,a.catalog.example,B.Catalog.Example.");

        // Then the connection records those two hosts as https origins on port 443, sorted
        TheSaveWasNotRefused();
        await TheMembersConnectionRecordsOrigins("https://a.catalog.example:443,https://b.catalog.example:443");
    }

    /// <summary>
    /// Each row is a way the origins do not fit the kind, or a catalog host that is not a host: refused with exactly the exception the store
    /// documents for it, nothing stored. The control row is an address kind given its one origin.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | situation                                         | refused                   |
        | an address kind is given its one origin           | none                      |
        | an address kind is given no origin                | ArgumentException         |
        | an address kind is given two origins              | ArgumentException         |
        | a catalog kind is given an origin                 | ArgumentException         |
        | an origin is built by hand, not in canonical form | ArgumentException         |
        | a catalog host is not a host                      | InvalidOperationException |
        """)]
    public async Task a_connection_whose_origins_do_not_fit_its_kind_is_refused_and_stores_nothing(string situation, string refused)
    {
        // Given a member with no connection
        await AMemberWithNoConnections();

        // When the member connects with those origins
        await TheMemberConnectsWith(situation);

        // Then the save is refused as the row says, and the member has a connection only when it was not
        TheSaveWasRefusedWith(refused);
        await TheMemberHasConnections(refused == "none" ? 1 : 0);
    }

    // ---------------------------------------------------------------- One connection per person and kind

    /// <summary>Connecting again replaces the first: one connection of the kind, the new secret opens, and the first blob is gone.</summary>
    [BobcatSpec]
    public async Task connecting_again_replaces_the_connection_and_deletes_its_old_blob()
    {
        // Given a member who has connected an address service
        await AMemberWithNoConnections();
        await TheMemberConnectsTheAddressServiceAt(Lan);
        await TheMemberHasConnected();

        // When the member connects the same kind again, at another address, with another token
        await TheMemberConnectsTheAddressServiceAgainAt("http://10.0.0.21:8123");

        // Then the member has exactly one connection of the kind, at the new address, and its secret is the new token
        TheSaveWasNotRefused();
        await TheMemberHasOneConnectionOfKindWithAccountAt("test_address", "Home", "http://10.0.0.21:8123");
        await TheMembersSecretOpensTo(AnotherToken);
        // And the install holds one blob, not the first one
        await TheInstallHoldsOneBlobAndItIsNotTheFirst();
    }

    /// <summary>
    /// The replace is one commit: when it fails, the first connection and its blob are both still there and the secret still opens, so
    /// connecting again never leaves the person with no connection.
    /// </summary>
    [BobcatSpec]
    public async Task a_reconnect_whose_commit_fails_leaves_the_first_connection_and_its_blob()
    {
        // Given a member who has connected an address service, and a commit that will fail when it stores a connection
        await AMemberWithNoConnections();
        await TheMemberConnectsTheAddressServiceAt(Lan);
        await TheMemberHasConnected();
        ACommitThatStoresAConnectionWillFail();

        // When the member connects the same kind again, at another address, with another token
        await TheMemberConnectsTheAddressServiceAgainAt("http://10.0.0.21:8123");

        // Then the save failed, the first connection is still at its first address, its secret opens to the first token, and there is one blob
        TheSaveWasRefusedWith("ConcurrencyException");
        await TheMemberHasOneConnectionOfKindWithAccountAt("test_address", "Home", Lan);
        await TheMembersSecretOpensTo(Token);
        await TheInstallHoldsBlobs(1);
    }

    /// <summary>One person's connection of a kind is not another person's, and not the same person's of another kind.</summary>
    [BobcatSpec]
    public async Task connecting_leaves_another_persons_connection_and_the_same_persons_other_kind_alone()
    {
        // Given another member's connection of the same kind, and the member's own connection of another kind
        await AMemberWithNoConnections();
        await AnotherMemberHasConnectedTheSameKind();
        await TheMemberHasConnectedACatalogService();

        // When the member connects the address service
        await TheMemberConnectsTheAddressServiceAt(Lan);

        // Then there are three connections, and each opens to its own token
        TheSaveWasNotRefused();
        await TheInstallHoldsConnectionsOfOwnersAndKinds(
            "member:test_address,member:test_catalog,other:test_address");
        await TheMembersSecretOpensTo(Token);
        await EachOtherConnectionStillOpensToItsOwnToken();
    }

    /// <summary>
    /// Two saves of one person's connection of a kind at the same moment: the one that commits second is told so, and the first stays.
    /// </summary>
    [BobcatSpec]
    public async Task of_two_saves_at_the_same_moment_the_later_commit_loses_and_the_earlier_stays()
    {
        // Given a member with no connection, and a first save held just before it commits
        await AMemberWithNoConnections();
        TheFirstSaveIsHeldJustBeforeItCommits();

        // When a second save of the same kind commits while the first is held, and then the first goes on
        await TheMemberSavesTwiceAtTheSameMoment();

        // Then the first is told another connection of that kind was saved at the same moment
        TheSaveWasRefusedBecauseOfARace();
        // And the member has the second one, one connection and one blob, and its secret is the second token
        await TheMemberHasOneConnectionOfKindWithAccountAt("test_address", "Home", "http://10.0.0.22:8123");
        await TheMembersSecretOpensTo(AnotherToken);
        await TheInstallHoldsBlobs(1);
    }

    /// <summary>Without a secrets key there is nothing to seal under: the save is refused and nothing is stored.</summary>
    [BobcatSpec]
    public async Task with_no_secrets_key_a_connection_is_refused_and_nothing_is_stored()
    {
        // Given a member with no connection, on an install with no secrets key
        await AMemberWithNoConnections();

        // When the member connects
        await TheMemberConnectsWithNoSecretsKey();

        // Then the save is refused, and there is no connection and no blob
        TheSaveWasRefusedWith("InvalidOperationException");
        await TheMemberHasConnections(0);
        await TheInstallHoldsBlobs(0);
    }

    /// <summary>
    /// A save the store can refuse on its own is refused before the store is asked anything: the candidate is prepared and
    /// sealed (or refused) before any session opens, so a database that answers nothing changes nothing. Each row saves through
    /// a store whose database is unreachable and expects the refusal the store documents - a database error, a null reference or
    /// a slow stall instead means the store asked the database first.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | saving                          | refused                  |
        | no kind                         | ArgumentNullException    |
        | an empty secret                 | ArgumentException        |
        | origins that do not fit the kind| ArgumentException        |
        | no secrets key                  | InvalidOperationException|
        """)]
    public async Task a_save_the_store_refuses_is_refused_before_the_database_is_asked_anything(string saving, string refused)
    {
        // Given a member with no connection
        await AMemberWithNoConnections();

        // When the member saves through a store whose database answers nothing
        await TheMemberSavesWithOnAStoreThatAnswersNothing(saving);

        // Then the save was refused as the row says, before the database was asked anything
        TheSaveWasRefusedWith(refused);
    }

    // ---------------------------------------------------------------- Who finds what

    /// <summary>A connection is found for its org, its owner and its kind, and for no other combination.</summary>
    [BobcatTheory]
    [BobcatExamples("""
        | asked                           | found | listed |
        | the member's, in the org        | true  | true   |
        | the member's, in another org    | false | false  |
        | another member's, in the org    | false | false  |
        | the member's other kind         | false | true   |
        """)]
    public async Task a_connection_is_found_for_its_org_owner_and_kind_and_listed_for_its_org_and_owner(string asked, bool found, bool listed)
    {
        // Given a member who has connected an address service
        await AMemberWithNoConnections();
        await TheMemberConnectsTheAddressServiceAt(Lan);

        // When it is asked for
        await TheConnectionIsAskedFor(asked);

        // Then find has it only for its org, owner and kind, and the list only for its org and owner
        TheConnectionIsFoundAndListed(found, listed);
    }

    // ---------------------------------------------------------------- What opens a secret

    /// <summary>
    /// A secret opens only for the record it was sealed for, as that record stands now. Each row is an edit made behind the store's back,
    /// straight in the table; the record is read as it stands after it. The control row is no edit.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | edit                                                | opens |
        | nothing                                             | true  |
        | its account is changed                              | false |
        | an origin is added                                  | false |
        | an origin's port is changed                         | false |
        | its kind is changed                                 | false |
        | its owner is changed                                | false |
        | its org is changed                                  | false |
        | it is pointed at another connection's blob          | false |
        | a commit name is added                              | false |
        | a commit email is added                             | false |
        | it has no commit members, as before there were any  | true  |
        """)]
    public async Task an_edited_record_does_not_open_its_secret(string edit, bool opens)
    {
        // Given a member who has connected two services, so there is another connection's blob to point at
        await AMemberWithNoConnections();
        await TheMemberConnectsTheAddressServiceAt(Lan);
        await TheMemberHasConnectedACatalogService();
        await TheMemberHasConnected();

        // And the record was edited in the table
        await TheRecordWasEditedInTheTable(edit);

        // When the secret is opened from the record as it stands now
        await TheSecretIsOpenedFromTheStoredRecord();

        // Then it opens only when nothing was edited, and never to the other connection's token
        await TheEditLandedInTheTable(edit);
        TheSecretOpensOnlyWhen(opens);
    }

    // ---------------------------------------------------------------- Removal

    /// <summary>Removing a connection deletes it and its blob.</summary>
    [BobcatSpec]
    public async Task removing_a_connection_deletes_it_and_its_blob()
    {
        // Given a member who has connected an address service
        await AMemberWithNoConnections();
        await TheMemberConnectsTheAddressServiceAt(Lan);
        await TheMemberHasConnected();

        // When the member removes it
        await TheMemberRemovesTheirConnection();

        // Then the removal says it was removed, and the member has no connection and the install no blob
        TheRemovalSays(true);
        await TheMemberHasConnections(0);
        await TheInstallHoldsBlobs(0);
    }

    /// <summary>A removal whose commit fails leaves the connection and its blob, so the connection still works: never a connection with no secret.</summary>
    [BobcatSpec]
    public async Task a_removal_whose_commit_fails_leaves_the_connection_and_its_blob()
    {
        // Given a member who has connected an address service, and a commit that will fail when it deletes a blob
        await AMemberWithNoConnections();
        await TheMemberConnectsTheAddressServiceAt(Lan);
        await TheMemberHasConnected();
        ACommitThatDeletesABlobWillFail();

        // When the member removes the connection
        await TheMemberRemovesTheirConnection();

        // Then the removal failed, and the connection and its blob are both still there, and the secret still opens
        TheRemovalFailedWith("ConcurrencyException");
        await TheMemberHasConnections(1);
        await TheInstallHoldsBlobs(1);
        await TheMembersSecretOpensTo(Token);
    }

    /// <summary>Only the owner, in their org, removes a connection; any other id removes nothing.</summary>
    [BobcatTheory]
    [BobcatExamples("""
        | remover                       | removed |
        | another member of the org     | false   |
        | the member, in another org    | false   |
        | the member, with an unknown id | false   |
        """)]
    public async Task only_the_owner_in_their_org_removes_a_connection(string remover, bool removed)
    {
        // Given a member who has connected an address service
        await AMemberWithNoConnections();
        await TheMemberConnectsTheAddressServiceAt(Lan);
        await TheMemberHasConnected();

        // When someone else removes it, by its id
        await SomeoneElseRemovesIt(remover);

        // Then nothing was removed: the connection and its blob are there, and the secret opens
        TheRemovalSays(removed);
        await TheMemberHasConnections(1);
        await TheInstallHoldsBlobs(1);
        await TheMembersSecretOpensTo(Token);
    }

    // ---------------------------------------------------------------- Every held secret is one the install will not send out

    /// <summary>The known secrets of the install include the token of every readable connection, in every org.</summary>
    [BobcatSpec]
    public async Task the_known_secrets_include_every_readable_connections_token_in_every_org()
    {
        // Given a member who has connected, and another member in another org who has too
        await AMemberWithNoConnections();
        await TheMemberConnectsTheAddressServiceAt(Lan);
        await AMemberOfAnotherOrgHasConnected();

        // When the connection secrets are listed
        await TheConnectionSecretsAreListed();

        // Then they are exactly the two tokens
        TheListedSecretsAre($"{Token},{AnotherToken}");
    }

    /// <summary>A connection that cannot be read is skipped, and does not hide the others.</summary>
    [BobcatSpec]
    public async Task an_unreadable_connection_is_skipped_and_the_others_are_still_listed()
    {
        // Given two connections of the member, one of which has been edited so that it no longer opens
        await AMemberWithNoConnections();
        await TheMemberConnectsTheAddressServiceAt(Lan);
        await TheMemberHasConnectedACatalogService();
        await TheMemberHasConnected();
        await TheRecordWasEditedInTheTable("its account is changed");

        // When the connection secrets are listed
        await TheConnectionSecretsAreListed();

        // Then only the one that still opens is listed
        TheListedSecretsAre(AnotherToken);
    }

    /// <summary>
    /// web_fetch will not fetch an address that carries a connection's token: the check that already covers provider keys covers every
    /// connection. The control row carries no token and is fetched.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | address                              | outcome   | requests |
        | carries the connection's token       | Failed    | 0        |
        | carries nothing                      | Succeeded | 1        |
        """)]
    public async Task web_fetch_refuses_an_address_that_carries_a_connections_token(string address, ToolOutcome outcome, int requests)
    {
        // Given an org whose agent may fetch from the web, and an admin with a connection whose token is not shaped like a key
        await AnOrgWhoseAgentMayFetch();
        await TheAdminHasConnected();
        APublicHostAnswers();

        // When the admin asks the agent in their private chat to fetch an address
        await TheAdminAsksTheAgentToFetch(address);

        // Then the fetch answers as the row says
        await TheFetchAnswers(outcome);
        // And as many requests went to the web as the answer needed
        TheWebWasAskedTimes(requests);
    }

    // ================================================================ Steps

    [Given("a member of an org with no connections")]
    public async Task AMemberWithNoConnections()
    {
        var connections = await RowsAsync<Connection>();
        ClaimEqual("connections in the install", connections.Count, 0);
    }

    [Given("the member has connected")]
    public async Task TheMemberHasConnected()
    {
        var connections = await RowsAsync<Connection>(c => c.Owner == _member);
        Claim(connections.Count > 0, "the member has a connection");
        _before = JsonSerializer.Serialize(connections.OrderBy(c => c.Id).ToList());
        _beforeBlobs = JsonSerializer.Serialize((await RowsAsync<SecretBlob>()).OrderBy(b => b.Id).ToList());
    }

    [Given("the member has connected a catalog service")]
    public async Task TheMemberHasConnectedACatalogService()
    {
        await SaveAsync(_member, _catalog, "person@example.test", [], AnotherToken);
    }

    [Given("another member has connected the same kind")]
    public async Task AnotherMemberHasConnectedTheSameKind()
    {
        await SaveAsync(_otherMember, _address, "Their home", [OriginOf("http://10.0.0.30:8123")], OtherMembersToken);
    }

    [Given("a member of another org has connected the same kind")]
    public async Task AMemberOfAnotherOrgHasConnected()
    {
        await SaveAsync(Guid.NewGuid(), _address, "Elsewhere", [OriginOf("http://10.0.1.20:8123")], AnotherToken, org: Guid.NewGuid());
    }

    [Given("the first save is held just before it commits")]
    public void TheFirstSaveIsHeldJustBeforeItCommits() =>
        _held = F.CommitFailure.HoldNextCommit(pending => pending.AllChangedFor<Connection>().Any());

    [Given("a commit that deletes a blob will fail")]
    public void ACommitThatDeletesABlobWillFail() => F.CommitFailure.ArmDeletions<SecretBlob>();

    [Given("a commit that stores a connection will fail")]
    public void ACommitThatStoresAConnectionWillFail() => F.CommitFailure.ArmCommit(u => u.Inserts().OfType<Connection>().Any());

    [Given("the record was edited in the table: {edit}")]
    public async Task TheRecordWasEditedInTheTable(string edit)
    {
        var address = (await RowsAsync<Connection>(c => c.Owner == _member && c.Kind == _address.Id)).Single();
        var other = (await RowsAsync<Connection>(c => c.Owner == _member && c.Kind == _catalog.Id)).SingleOrDefault();
        var schema = F.Host.DocumentStore().Options.DatabaseSchemaName;
        var connection = $"{schema}.mt_doc_connection";

        await using var session = F.Host.DocumentStore().LightweightSession();
        switch (edit)
        {
            case "nothing":
                break;
            case "its account is changed":
                session.QueueSqlCommand($"update {connection} set data = jsonb_set(data, '{{Account}}', '\"Edited\"') where id = ?", address.Id);
                break;
            case "an origin is added":
                session.QueueSqlCommand($"update {connection} set data = jsonb_set(data, '{{Origins}}', (data->'Origins') || '[\"https://elsewhere.example:443\"]'::jsonb) where id = ?", address.Id);
                break;
            case "an origin's port is changed":
                session.QueueSqlCommand($"update {connection} set data = replace(data::text, ':8123', ':8124')::jsonb where id = ?", address.Id);
                break;
            case "its kind is changed":
                session.QueueSqlCommand($"update {connection} set data = jsonb_set(data, '{{Kind}}', '\"other_kind\"') where id = ?", address.Id);
                break;
            case "its owner is changed":
                session.QueueSqlCommand($"update {connection} set data = jsonb_set(data, '{{Owner}}', to_jsonb(?::text)) where id = ?", Guid.NewGuid(), address.Id);
                break;
            case "its org is changed":
                session.QueueSqlCommand($"update {connection} set data = jsonb_set(data, '{{OrgId}}', to_jsonb(?::text)) where id = ?", Guid.NewGuid(), address.Id);
                break;
            case "it is pointed at another connection's blob":
                session.QueueSqlCommand($"update {connection} set data = jsonb_set(data, '{{SecretBlobId}}', to_jsonb(?::text)) where id = ?", other!.SecretBlobId, address.Id);
                break;
            case "a commit name is added":
                session.QueueSqlCommand($"update {connection} set data = jsonb_set(data, '{{CommitName}}', '\"Edited\"') where id = ?", address.Id);
                break;
            case "a commit email is added":
                session.QueueSqlCommand($"update {connection} set data = jsonb_set(data, '{{CommitEmail}}', '\"edited@example.test\"') where id = ?", address.Id);
                break;
            case "it has no commit members, as before there were any":
                session.QueueSqlCommand($"update {connection} set data = data - 'CommitName' - 'CommitEmail' where id = ?", address.Id);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(edit), edit, "no such edit");
        }
        await session.SaveChangesAsync();
    }

    [When("the member connects the address service at {address}")]
    public Task TheMemberConnectsTheAddressServiceAt(string address) =>
        ActAsync("the member connects the address service", () => SaveAsync(_member, _address, "Home", [OriginOf(address)], Token));

    [When("the member connects the same kind again at {address}, with another token")]
    public Task TheMemberConnectsTheAddressServiceAgainAt(string address) =>
        ActAsync("the member connects the address service again", () => SaveAsync(_member, _address, "Home", [OriginOf(address)], AnotherToken));

    [When("the member connects a catalog service whose hosts are {hosts}")]
    public Task TheMemberConnectsACatalogServiceWithHosts(string hosts) =>
        ActAsync("the member connects a catalog service", () => SaveAsync(_member, new TestCatalogKind(hosts.Split(',')), "person@example.test", [], Token));

    [When("the member connects: {situation}")]
    public Task TheMemberConnectsWith(string situation) =>
        ActAsync("the member connects", () => situation switch
        {
            "an address kind is given its one origin" => SaveAsync(_member, _address, "Home", [OriginOf(Lan)], Token),
            "an address kind is given no origin" => SaveAsync(_member, _address, "Home", [], Token),
            "an address kind is given two origins" => SaveAsync(_member, _address, "Home", [OriginOf(Lan), OriginOf("http://10.0.0.21:8123")], Token),
            "a catalog kind is given an origin" => SaveAsync(_member, _catalog, "person@example.test", [OriginOf("https://api.catalog.example")], Token),
            "an origin is built by hand, not in canonical form" => SaveAsync(_member, _address, "Home", [new Origin("HTTP", "10.0.0.20", 8123)], Token),
            "a catalog host is not a host" => SaveAsync(_member, new TestCatalogKind("not a host"), "x", [], Token),
            _ => throw new ArgumentOutOfRangeException(nameof(situation), situation, "no such situation"),
        });

    [When("the member saves on an install with no secrets key")]
    public Task TheMemberConnectsWithNoSecretsKey() =>
        ActAsync("the member connects with no secrets key", async () =>
        {
            var store = new ConnectionStore(F.Host.DocumentStore(), TestKeys.None());
            await store.SaveAsync(Org, new PersonId(_member), _address, "Home", [OriginOf(Lan)], Token, null, null, CancellationToken.None);
        });

    [When("the member saves with {saving}, on a store whose database answers nothing")]
    public Task TheMemberSavesWithOnAStoreThatAnswersNothing(string saving) =>
        ActAsync("the member saves through a store that answers nothing", () => saving switch
        {
            // Every row but the last carries a key that passes, so each refusal is the row's own; the dead database can only be
            // reached by a save that asks it before the candidate is prepared.
            "no kind" => new ConnectionStore(DeadStore(), TestKeys.Present()).SaveAsync(Org, new PersonId(_member), null!, "Home", [OriginOf(Lan)], Token, null, null, CancellationToken.None),
            "an empty secret" => new ConnectionStore(DeadStore(), TestKeys.Present()).SaveAsync(Org, new PersonId(_member), _address, "Home", [OriginOf(Lan)], "", null, null, CancellationToken.None),
            "origins that do not fit the kind" => new ConnectionStore(DeadStore(), TestKeys.Present()).SaveAsync(Org, new PersonId(_member), _address, "Home", [OriginOf(Lan), OriginOf("http://10.0.0.21:8123")], Token, null, null, CancellationToken.None),
            "no secrets key" => new ConnectionStore(DeadStore(), TestKeys.None()).SaveAsync(Org, new PersonId(_member), _address, "Home", [OriginOf(Lan)], Token, null, null, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(saving), saving, "no such saving"),
        });

    [When("the member saves twice at the same moment, the first held until the second has committed")]
    public Task TheMemberSavesTwiceAtTheSameMoment() =>
        ActAsync("the member saves twice at the same moment", async () =>
        {
            var first = Task.Run(async () =>
            {
                try { await SaveAsync(_member, _address, "Home", [OriginOf("http://10.0.0.21:8123")], Token); }
                catch (Exception e) { _refusal = e; }
            });
            await _held!.Reached;
            await SaveAsync(_member, _address, "Home", [OriginOf("http://10.0.0.22:8123")], AnotherToken);
            _held.Release();
            await first;
        });

    [When("the connection is asked for: {asked}")]
    public Task TheConnectionIsAskedFor(string asked) =>
        ActAsync("the connection is asked for", async () =>
        {
            var (org, owner, kind) = asked switch
            {
                "the member's, in the org" => (_org, _member, _address.Id),
                "the member's, in another org" => (Guid.NewGuid(), _member, _address.Id),
                "another member's, in the org" => (_org, _otherMember, _address.Id),
                "the member's other kind" => (_org, _member, _catalog.Id),
                _ => throw new ArgumentOutOfRangeException(nameof(asked), asked, "no such question"),
            };
            _found = await UsingStoreAsync(async s => await s.FindAsync(new OrgId(org), new PersonId(owner), kind, CancellationToken.None));
            _listed = await UsingStoreAsync(async s => await s.ListAsync(new OrgId(org), new PersonId(owner), CancellationToken.None));
        });

    [When("the member's secret is opened from the record as it stands now")]
    public Task TheSecretIsOpenedFromTheStoredRecord() =>
        ActAsync("the secret is opened from the stored record", async () =>
        {
            var id = _openedId();
            var current = (await RowsAsync<Connection>(c => c.Id == id)).Single();
            _opened = await UsingStoreAsync(async s => await s.SecretOfAsync(current, CancellationToken.None));
        });

    [When("the member removes their connection")]
    public Task TheMemberRemovesTheirConnection() =>
        ActAsync("the member removes their connection", async () =>
        {
            var id = (await RowsAsync<Connection>(c => c.Owner == _member)).Single().Id;
            _removed = await UsingStoreAsync(async s => await s.RemoveAsync(Org, new PersonId(_member), id, CancellationToken.None));
        });

    [When("someone else removes it: {remover}")]
    public Task SomeoneElseRemovesIt(string remover) =>
        ActAsync("someone else removes the connection", async () =>
        {
            var id = (await RowsAsync<Connection>(c => c.Owner == _member)).Single().Id;
            var (org, owner, target) = remover switch
            {
                "another member of the org" => (_org, _otherMember, id),
                "the member, in another org" => (Guid.NewGuid(), _member, id),
                "the member, with an unknown id" => (_org, _member, Guid.NewGuid()),
                _ => throw new ArgumentOutOfRangeException(nameof(remover), remover, "no such remover"),
            };
            _removed = await UsingStoreAsync(async s => await s.RemoveAsync(new OrgId(org), new PersonId(owner), target, CancellationToken.None));
        });

    [When("the connection secrets are listed")]
    public Task TheConnectionSecretsAreListed() =>
        ActAsync("the connection secrets are listed", async () =>
        {
            var source = F.Host.Services.GetServices<IKnownSecrets>().OfType<ConnectionSecrets>().Single();
            _listedSecrets = [.. await source.ListAsync(CancellationToken.None)];
        });

    [Then("the save was not refused")]
    public void TheSaveWasNotRefused() => Claim(_refusal is null, $"the save was refused: {_refusal}");

    [Then("the save was refused with {refused}, or saved for none")]
    public void TheSaveWasRefusedWith(string refused) => TheActFailedWith(refused);

    [Then("the removal failed with {refused}")]
    public void TheRemovalFailedWith(string refused) => TheActFailedWith(refused);

    [Then("the save was refused because another save of the kind won")]
    public void TheSaveWasRefusedBecauseOfARace() =>
        Claim(_refusal is ConnectionRaceException, $"expected a ConnectionRaceException, got {_refusal?.GetType().Name ?? "no refusal"}");

    [Then("the member has {count} connection(s)")]
    public async Task TheMemberHasConnections(int count) =>
        ClaimEqual("the member's connections", (await RowsAsync<Connection>(c => c.Owner == _member)).Count, count);

    [Then("the member has exactly one connection, of kind {kind}, with account {account}, recorded at {origin} and nowhere else")]
    public async Task TheMemberHasOneConnectionOfKindWithAccountAt(string kind, string account, string origin)
    {
        var connections = await RowsAsync<Connection>(c => c.Owner == _member && c.Kind == kind);
        ClaimEqual("connections of the kind", connections.Count, 1);
        if (connections.Count != 1) return;
        ClaimEqual("account", connections[0].Account, account);
        ThenExactly("origins", connections[0].Origins, OriginOf(origin).ToString());
        ClaimEqual("org", connections[0].OrgId, _org);
    }

    [Then("the member's connection records the origins {origins}")]
    public async Task TheMembersConnectionRecordsOrigins(string origins)
    {
        var connection = (await RowsAsync<Connection>(c => c.Owner == _member)).Single();
        ThenExactly("origins", connection.Origins, origins.Split(','));
    }

    [Then("the member's secret opens to the token {which}")]
    public async Task TheMembersSecretOpensTo(string which)
    {
        var connection = (await RowsAsync<Connection>(c => c.Owner == _member && c.Kind == _address.Id)).Single();
        var secret = await UsingStoreAsync(async s => await s.SecretOfAsync(connection, CancellationToken.None));
        ClaimEqual("the secret", secret, which);
    }

    [Then("the token is held in no column of any table and no log entry")]
    public async Task TheTokenIsNowhereInTheInstall()
    {
        var scan = await F.EverywhereAsync(Token);
        ThenNone("places holding the token", scan.Places);
    }

    [Then("the install holds one blob, and it is not the first")]
    public async Task TheInstallHoldsOneBlobAndItIsNotTheFirst()
    {
        var blobs = await RowsAsync<SecretBlob>();
        ClaimEqual("blobs", blobs.Count, 1);
        var first = JsonSerializer.Deserialize<List<Connection>>(_before!)!.Single().SecretBlobId;
        Claim(blobs.All(b => b.Id != first), "the first blob is still stored");
    }

    [Then("the install holds {count} blob(s)")]
    public async Task TheInstallHoldsBlobs(int count) =>
        ClaimEqual("blobs", (await RowsAsync<SecretBlob>()).Count, count);

    [Then("the install holds connections of {owners}")]
    public async Task TheInstallHoldsConnectionsOfOwnersAndKinds(string owners)
    {
        var all = await RowsAsync<Connection>();
        var shown = all.Select(c => $"{(c.Owner == _member ? "member" : c.Owner == _otherMember ? "other" : "?")}:{c.Kind}").Order(StringComparer.Ordinal);
        ThenExactly("connections", shown, owners.Split(','));
    }

    [Then("each other connection still opens to its own token")]
    public async Task EachOtherConnectionStillOpensToItsOwnToken()
    {
        var other = (await RowsAsync<Connection>(c => c.Owner == _otherMember)).Single();
        ClaimEqual("the other member's secret", await UsingStoreAsync(async s => await s.SecretOfAsync(other, CancellationToken.None)), OtherMembersToken);
        var catalog = (await RowsAsync<Connection>(c => c.Owner == _member && c.Kind == _catalog.Id)).Single();
        ClaimEqual("the catalog secret", await UsingStoreAsync(async s => await s.SecretOfAsync(catalog, CancellationToken.None)), AnotherToken);
    }

    [Then("it is found: {found}, and listed: {listed}")]
    public void TheConnectionIsFoundAndListed(bool found, bool listed)
    {
        ClaimEqual("found by find", _found is not null, found);
        ClaimEqual("listed", _listed!.Any(c => c.Kind == _address.Id), listed);
    }

    [Then("the edit landed in the table: {edit}")]
    public async Task TheEditLandedInTheTable(string edit)
    {
        // The edit landed (or, for the control, nothing changed): the connection records read now, and the blobs, are compared with what
        // was stored before. Every edit changes a record and no blob.
        var ids = JsonSerializer.Deserialize<List<Connection>>(_before!)!.Select(c => c.Id).ToList();
        var records = JsonSerializer.Serialize((await RowsAsync<Connection>(c => ids.Contains(c.Id))).OrderBy(c => c.Id).ToList());
        var blobs = JsonSerializer.Serialize((await RowsAsync<SecretBlob>()).OrderBy(b => b.Id).ToList());
        // A record without the commit members reads as one whose members are null, so that edit changes the row and not what is read.
        ClaimEqual("a connection record changed", records != _before, edit is not ("nothing" or "it has no commit members, as before there were any"));
        ClaimEqual("a blob changed", blobs != _beforeBlobs, false);
    }

    [Then("the secret opens: {opens}, and never to the other connection's token")]
    public void TheSecretOpensOnlyWhen(bool opens)
    {
        ClaimEqual("opened", _opened is not null, opens);
        if (opens) ClaimEqual("the secret", _opened, Token);
        Claim(_opened != AnotherToken, "the secret opened to the other connection's token");
    }

    [Then("the removal says removed: {removed}")]
    public void TheRemovalSays(bool removed) => ClaimEqual("removed", _removed, (bool?)removed);

    [Then("the listed secrets are exactly {secrets}")]
    public void TheListedSecretsAre(string secrets) =>
        ThenExactly("listed secrets", _listedSecrets!.Order(StringComparer.Ordinal), [.. secrets.Split(',').Order(StringComparer.Ordinal)]);

    // ---------------------------------------------------------------- web_fetch

    [Given("an org whose agent may fetch from the web")]
    public async Task AnOrgWhoseAgentMayFetch()
    {
        _people = await F.FamilyAsync(provider: "fake", tools: ["web_fetch"]);
        await using var q = F.Query();
        _webOrg = (await q.LoadAsync<Meshstead.Orgs.Person>(_people.Jeff)).ShouldNotBeNull().OrgId;
    }

    [Given("the admin has connected a service, whose token is not shaped like a key")]
    public async Task TheAdminHasConnected()
    {
        await SaveAsync(_people.Jeff, _address, "Home", [OriginOf(Lan)], Token, org: _webOrg);
    }

    [Given("a public host answers")]
    public void APublicHostAnswers()
    {
        F.WebFetch.Resolver.Answer("x.example", "93.184.216.34");
        F.WebFetch.Web.Page("x.example", "/page", "text/html; charset=utf-8", "<p>hello</p>");
        F.WebFetch.Web.Page("x.example", $"/page?token={Token}", "text/html; charset=utf-8", "<p>hello</p>");
    }

    [When("the admin asks the agent in their private chat to fetch an address that {address}")]
    public Task TheAdminAsksTheAgentToFetch(string address)
    {
        var url = address == "carries nothing" ? "http://x.example/page" : $"http://x.example/page?token={Token}";
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "web_fetch", JsonSerializer.Serialize(new { url }))]));
        F.Model.Reply = _ => "all done";
        // The address is in the admin's own message, so the turn has seen it and only the key check can stop the fetch.
        return WhenRequested("the admin posts in their private chat", _people.Jeff,
            s => s.Post.Json(new { text = $"Can you fetch {url} for me?" }).ToUrl($"/api/threads/{_people.PJThread}/messages"), answers: 202);
    }

    [Then("the fetch answers {outcome}")]
    public async Task TheFetchAnswers(ToolOutcome outcome)
    {
        var events = await F.ThreadEventsAsync(_people.PJThread);
        var answers = events.OfType<ToolCallCompleted>().ToList();
        ThenExactly("tool answers", answers.Select(a => a.Outcome == ToolOutcome.Succeeded ? "Succeeded" : $"{a.Outcome}: {a.Content}"), outcome == ToolOutcome.Succeeded ? "Succeeded" : $"{outcome}: {FetchRefusal}");
    }

    [Then("the web was asked {requests} time(s)")]
    public void TheWebWasAskedTimes(int requests)
    {
        if (requests == 0)
        {
            ThenNone("requests to the web", F.WebFetch.Web.Requests);
            ThenNone("addresses dialled", F.WebFetch.Dialled.Select(d => d.ToString()));
            ThenNone("lookups", F.WebFetch.Resolver.Lookups);
        }
        else
        {
            ClaimEqual("requests to the web", F.WebFetch.Web.Requests.Count, requests);
        }
    }

    // ---------------------------------------------------------------- Mechanics

    private Guid _webOrg;
    private Connection? _found;
    private IReadOnlyList<Connection>? _listed;
    private List<string>? _listedSecrets;

    /// <summary>The id of the connection the secret is opened for: the member's address connection, found by its original id.</summary>
    private Guid _openedId() => JsonSerializer.Deserialize<List<Connection>>(_before!)!.Single(c => c.Kind == _address.Id).Id;

    /// <summary>
    /// The act failed with exactly <paramref name="refused"/> (its type, not a subclass: an <see cref="ArgumentOutOfRangeException"/> from
    /// a bug is not the store's <see cref="ArgumentException"/>), or did not fail for <c>none</c>.
    /// </summary>
    private void TheActFailedWith(string refused)
    {
        var expected = refused switch
        {
            "none" => null,
            "ArgumentException" => typeof(ArgumentException),
            "ArgumentNullException" => typeof(ArgumentNullException),
            "InvalidOperationException" => typeof(InvalidOperationException),
            "ConcurrencyException" => typeof(JasperFx.ConcurrencyException),
            _ => throw new ArgumentOutOfRangeException(nameof(refused), refused, "no such refusal"),
        };
        Claim(_refusal?.GetType() == expected,
            $"expected {expected?.Name ?? "no failure"}, got {(_refusal is null ? "no failure" : $"{_refusal.GetType().Name}: {_refusal.Message}")}");
    }

    /// <summary>An act that may be refused: the refusal is kept for the Then steps, which say whether it was expected.</summary>
    private Task ActAsync(string description, Func<Task> act) =>
        WhenTracked(description, async () =>
        {
            try { await act(); }
            catch (Exception e) { _refusal = e; }
        });

    /// <summary>A document store whose database answers nothing (TEST-NET-1, one-second connect timeout): any save that asks it
    /// anything fails as a database error, so a row that sees the store's own refusal proved it never asked.</summary>
    private static IDocumentStore DeadStore() =>
        DocumentStore.For(options => options.Connection(
            "Host=192.0.2.1;Database=meshstead_unreachable;Username=meshstead;Password=meshstead;Timeout=1;Maximum Pool Size=1"));

    private async Task SaveAsync(Guid member, IConnectionKind kind, string account, IReadOnlyList<Origin> origins, string token, Guid? org = null) =>
        _ = await UsingStoreAsync(async s => await s.SaveAsync(new OrgId(org ?? _org), new PersonId(member), kind, account, origins, token, null, null, CancellationToken.None));

    private async Task<T> UsingStoreAsync<T>(Func<ConnectionStore, Task<T>> use)
    {
        await using var scope = F.Host.Services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<ConnectionStore>());
    }

    private async Task<List<T>> RowsAsync<T>(System.Linq.Expressions.Expression<Func<T, bool>>? where = null) where T : class
    {
        await using var q = F.Query();
        var query = q.Query<T>();
        return [.. await (where is null ? query : query.Where(where)).ToListAsync()];
    }
}
