using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Text;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Connections;
using Meshstead.Plugins.GitHub;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools.Git;
using Meshstead.Web.Tests.Connections;
using Meshstead.Web.Tests.Specs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// A command's Git transports, resolved by the broker for the turn's authenticated speaker (credential-brokered Git, Task 5):
/// the speaker's own message leases their connection wherever it runs, and their own job's run leases it too (a job's turn is
/// built only in the owner's private room, with the owner as its whole audience); every other shape - several initiators, an
/// agent's turn, a job-shaped turn in a shared room or before a wider audience, another person's turn - gets no lease and no
/// descriptor, so anonymous Git stays available and nothing of another person's connection is reached. A connection whose secret
/// no longer opens fails closed for that provider only; a store that cannot be read makes every provider unavailable, never
/// "no connection". The lease signs with the stored account and secret, and nothing of the secret is in any printed form.
/// </summary>
[BobcatFeature("A command's Git credential")]
[UnsupportedOSPlatform("windows")]
public class GitBrokerAccessSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private const string Token = "ztk-PLAIN-git-task5-7Qf2Lm9XaB4cD8eG1hJ5";
    private const string Login = "jeffcj";
    private const string Kind = "github";
    private const string GitHost = "github.com";

    private Family _people = null!;
    private Guid _org;
    private Guid _connection;
    private IReadOnlyList<GitTransportOption>? _resolved;

    // ---------------------------------------------------------------- Who may hold a lease

    /// <summary>
    /// Every row is one turn shape. The speaker's own message leases their connection wherever it runs, and their own job's run
    /// leases it in their private chat with the owner as its whole audience; every other shape gets no lease and no descriptor.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | theTurnIs                   | inRoom        | speakingTo  | lease |
        | the speaker's own message   | their room    | the speaker | yes   |
        | the speaker's own message   | a shared room | everyone    | yes   |
        | the speaker's own job's run | their room    | the speaker | yes   |
        | the speaker's own message and a job | their room | the speaker | none |
        | an agent's turn             | their room    | the speaker | none  |
        | the speaker's own job's run | a shared room | the speaker | none  |
        | the speaker's own job's run | their room    | everyone    | none  |
        """)]
    public async Task a_turn_leases_the_speakers_connection_only_in_the_owners_own_shapes(string theTurnIs, string inRoom,
        string speakingTo, string lease)
    {
        // Given a person who has connected GitHub
        await AFamilyWithJeffWhoConnectedGitHub();

        // When the turn's Git broker resolves: {theTurnIs}, {inRoom}, {speakingTo}
        await TheTurnsGitBrokerResolves(theTurnIs, inRoom, speakingTo);

        // Then the connection is leased or no descriptor resolves, as the row says
        if (lease == "yes")
            TheSpeakersConnectionIsLeased();
        else
            ThenNone("resolved Git transports", _resolved!.Select(o => o.Provider.Id));
    }

    /// <summary>
    /// Another person's connection is never reachable: a turn that would lease (the speaker's own message) resolves no descriptor
    /// when the speaker has no connection, even with the other person in the room's audience. Only the speaker's own record may
    /// lease - the audience never names whose credential a run gets.
    /// </summary>
    [BobcatSpec]
    public async Task another_persons_turn_resolves_no_descriptor_even_where_a_lease_would_be_given()
    {
        // Given a family of which Jeff has connected GitHub
        await AFamilyWithJeffWhoConnectedGitHub();

        // When Amanda's own message, speaking to Amanda and Jeff, resolves
        await TheTurnsGitBrokerResolves("the speaker's own message", "their room", "the speaker and Jeff", speaker: _people.Amanda);

        // Then no descriptor resolves: Jeff's connection is not reachable from Amanda's turn
        ThenNone("resolved Git transports", _resolved!.Select(o => o.Provider.Id));
    }

    // ---------------------------------------------------------------- Signed hosts and the commit identity

    /// <summary>
    /// A connection signs only for the API hosts among the origins it recorded, and carries the commit identity it recorded: each row is a
    /// connection as it was made - now, or before there were uploads and identities.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | made                                   | signs                              | identity                                                  |
        | now                                    | api.github.com, uploads.github.com | jeffcj / 583231+jeffcj@users.noreply.github.com           |
        | before there were uploads or identities | api.github.com                    | none                                                      |
        """)]
    public async Task a_connection_signs_for_the_api_hosts_it_recorded_and_carries_the_identity_it_recorded(string made, string signs, string identity)
    {
        // Given a person whose connection was made as the row says
        await AFamilyWithJeffWhoConnectedGitHub();
        if (made != "now") await JeffsConnectionIsOneMadeBefore();

        // When the speaker's own message resolves
        await TheTurnsGitBrokerResolves("the speaker's own message", "their room", "the speaker");

        // Then the connection is leased, for those hosts and with that identity
        ThenExactly("resolved Git transports", _resolved!.Select(Describe), [$"{Kind} {_connection} leased"]);
        TheOptionSigns(signs);
        TheIdentityIs(identity);
    }

    // ---------------------------------------------------------------- Fail closed

    /// <summary>A connection whose secret no longer opens yields an unavailable descriptor for that provider - its id, no lease.</summary>
    [BobcatSpec]
    public async Task a_connection_whose_secret_no_longer_opens_fails_closed_for_its_provider()
    {
        // Given a person who has connected GitHub, whose stored record was then edited behind the store's back
        await AFamilyWithJeffWhoConnectedGitHub();
        await TheConnectionsAccountWasEditedInTheTable();

        // When the speaker's own message resolves
        await TheTurnsGitBrokerResolves("the speaker's own message", "their room", "the speaker");

        // Then the provider resolves unavailable, with the connection's id and no lease, and no other descriptor appears
        ThenExactly("resolved Git transports", _resolved!.Select(Describe), [$"{Kind} {_connection} unavailable"]);
        // And it still names its hosts, so a command is told they are unavailable, and carries no identity
        TheOptionSigns("api.github.com, uploads.github.com");
        TheIdentityIs("none");
    }

    /// <summary>A store that cannot be read makes every registered provider unavailable, never an empty list that would read as "no connection".</summary>
    [BobcatSpec]
    public async Task a_store_that_cannot_be_read_makes_every_provider_unavailable()
    {
        // Given a person whose own message would lease their connection, and a store that refuses every connection
        await AFamilyWithJeffWhoConnectedGitHub();

        // When the broker resolves against the unreadable store
        await TheBrokerResolvesAgainstAnUnreadableStore();

        // Then every registered Git provider resolves unavailable, with no connection id and no lease
        ThenExactly("resolved Git transports", _resolved!.Select(Describe), [$"{Kind}  unavailable"]);
        // And it names the kind's hosts and carries no identity
        TheOptionSigns("api.github.com, uploads.github.com");
        TheIdentityIs("none");
    }

    // ---------------------------------------------------------------- Steps

    [Given("a family of which Jeff has connected GitHub")]
    public async Task AFamilyWithJeffWhoConnectedGitHub()
    {
        _people = await F.FamilyAsync();
        await F.EnablePluginsAsync(_people.Jeff, "github");
        _org = await F.OrgOfAsync(_people.Jeff);
        F.GitHubApi.Answer("/user", 200, """{"login": "jeffcj", "id": 583231}""");
        await WhenRequested("Jeff connects GitHub", _people.Jeff, s => s.Put.Json(new { secret = Token }).ToUrl($"/api/me/git/connections/{Kind}"),
            answers: 200);
        await using var session = F.Query();
        _connection = (await session.Query<Connection>()
            .Where(c => c.Owner == _people.Jeff && c.Kind == Kind)
            .SingleAsync()).Id;
    }

    [When("the turn's Git broker resolves: {theTurnIs}, {inRoom}, {speakingTo}")]
    public async Task TheTurnsGitBrokerResolves(string theTurnIs, string inRoom, string speakingTo, Guid? speaker = null)
    {
        using var scope = F.Host.Services.CreateScope();
        _resolved = await scope.ServiceProvider.GetRequiredService<IGitBrokerAccess>()
            .ResolveAsync(Ctx(theTurnIs, inRoom, speakingTo, new PersonId(speaker ?? _people.Jeff)), CancellationToken.None);
    }

    [When("the broker resolves against an unreadable store")]
    public async Task TheBrokerResolvesAgainstAnUnreadableStore()
    {
        // A real store that refuses every connection, as a database outage would: the loopback's port 1 accepts nothing.
        var dead = new NpgsqlConnectionStringBuilder(F.ConnectionString) { Port = 1 }.ConnectionString;
        await using var store = DocumentStore.For(options => options.Connection(dead));
        var broker = new GitBrokerAccess(new GitProviderCatalog([new GitHubKind()]),
            new ConnectionStore(store, TestKeys.Present()), NullLogger<GitBrokerAccess>.Instance);
        _resolved = await broker.ResolveAsync(Ctx("the speaker's own message", "their room", "the speaker", new PersonId(_people.Jeff)),
            CancellationToken.None);
    }

    [Given("Jeff's connection is one made before there were uploads or identities")]
    public async Task JeffsConnectionIsOneMadeBefore()
    {
        // What the store wrote before: the two origins there were, no commit members, sealed under that record.
        await using var session = F.Host.DocumentStore().LightweightSession();
        var connection = (await session.LoadAsync<Connection>(_connection)).ShouldNotBeNull();
        connection.Origins = ["https://api.github.com:443", "https://github.com:443"];
        connection.CommitName = connection.CommitEmail = null;
        var key = F.Host.Services.GetRequiredService<SecretKey>();
        var sealedSecret = SecretBox.Seal(Token,
            new SecretBinding(connection.OrgId, connection.Owner, connection.Id, connection.Kind, connection.Account, connection.Origins), key);
        var blob = (await session.LoadAsync<SecretBlob>(connection.SecretBlobId)).ShouldNotBeNull();
        (blob.WrapNonce, blob.WrappedDek, blob.PayloadNonce, blob.Payload) =
            (sealedSecret.WrapNonce, sealedSecret.WrappedDek, sealedSecret.PayloadNonce, sealedSecret.Payload);
        session.Store(connection);
        session.Store(blob);
        session.QueueSqlCommand($"update {F.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_connection set data = data - 'CommitName' - 'CommitEmail' where id = ?", _connection);
        await session.SaveChangesAsync();
    }

    [Given("the connection's account was edited in the table")]
    public async Task TheConnectionsAccountWasEditedInTheTable()
    {
        var schema = F.Host.DocumentStore().Options.DatabaseSchemaName;
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.QueueSqlCommand(
            $"update {schema}.mt_doc_connection set data = jsonb_set(data, '{{Account}}', '\"edited\"') where id = ?", _connection);
        await session.SaveChangesAsync();
    }

    [Then("the speaker's connection is leased: its id, the account, and a lease that signs")]
    public void TheSpeakersConnectionIsLeased()
    {
        ThenExactly("resolved Git transports", _resolved!.Select(Describe), [$"{Kind} {_connection} leased"]);
        var option = _resolved.ShouldHaveSingleItem();
        ClaimEqual("the provider's Git host", option.Transport.Host, GitHost);
        using var request = new HttpRequestMessage();
        Claim(option.Lease is not null && option.Lease.SignBasic(request), "the lease signs a Git request");
        ClaimEqual("the authorization", request.Headers.Authorization!.ToString(),
            $"Basic {Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Login}:{Token}"))}");
        Claim(option.Lease is not null && option.Lease.SignBearer(request), "the lease signs an API request");
        ClaimEqual("the API authorization", request.Headers.Authorization!.ToString(), $"Bearer {Token}");
        Claim(!option.ToString().Contains(Token, StringComparison.Ordinal), "the option's printed form holds no token");
        Claim(!option.Lease!.ToString()!.Contains(Token, StringComparison.Ordinal), "the lease's printed form holds no token");
    }

    [Then("the option and its descriptor sign for exactly {hosts}")]
    public void TheOptionSigns(string hosts)
    {
        var option = _resolved!.ShouldHaveSingleItem();
        ClaimEqual("the option's signed hosts", string.Join(", ", option.SignedHosts), hosts);
        ClaimEqual("the descriptor's signed hosts", string.Join(", ", option.Transport.SignedHosts ?? []), hosts);
    }

    [Then("the descriptor's commit identity is {identity}")]
    public void TheIdentityIs(string identity)
    {
        var transport = _resolved!.ShouldHaveSingleItem().Transport;
        ClaimEqual("the identity", transport.CommitName is null && transport.CommitEmail is null ? "none" : $"{transport.CommitName} / {transport.CommitEmail}", identity);
    }

    private static string Describe(GitTransportOption option) =>
        $"{option.Provider.Id} {option.ConnectionId?.ToString() ?? ""} {(option.Lease is null ? "unavailable" : "leased")}";

    /// <summary>The turn context of the row's shape: <paramref name="speaker"/> in <paramref name="inRoom"/> speaking to
    /// <paramref name="speakingTo"/>, started by <paramref name="theTurnIs"/>. Only ids the production builder binds are set.</summary>
    private TurnContext Ctx(string theTurnIs, string inRoom, string speakingTo, PersonId speaker)
    {
        var agent = new AgentId("helper");
        var room = inRoom == "their room" ? Room.PrivateRoomId(speaker, agent) : Guid.NewGuid();
        IReadOnlyList<Initiator> initiators = theTurnIs switch
        {
            "the speaker's own message" => [Initiators.Person(speaker)],
            "the speaker's own job's run" => [Initiators.Job(Guid.NewGuid())],
            "the speaker's own message and a job" => [Initiators.Person(speaker), Initiators.Job(Guid.NewGuid())],
            "an agent's turn" => [new Initiator(InitiatorKind.Agent, "agent-root")],
            _ => throw new ArgumentOutOfRangeException(nameof(theTurnIs), theTurnIs, "no such turn"),
        };
        IReadOnlySet<PersonId> audience = speakingTo switch
        {
            "the speaker" => new HashSet<PersonId> { speaker },
            "the speaker and Jeff" => new HashSet<PersonId> { speaker, new(_people.Jeff) },
            "everyone" => new HashSet<PersonId> { speaker, new(_people.Amanda), new(_people.Gus) },
            _ => throw new ArgumentOutOfRangeException(nameof(speakingTo), speakingTo, "no such audience"),
        };
        return new TurnContext(new OrgId(_org), new RoomId(room), new ThreadId(Guid.NewGuid()), speaker, audience, agent,
            ActingAgent: null, initiators, new TurnId(Guid.NewGuid()));
    }
}
