using System.Net.Http.Headers;
using System.Text;
using Bobcat;
using Bobcat.Xunit;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Meshstead.Web.Tests.Specs;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// Durable revocation of a Git connection (credential-brokered Git, Task 5): replacing or removing a connection sends one
/// ids-only <see cref="GitConnectionRevoked"/> in the same commit that stores the change, and the cut it drives disposes the
/// id's leases on the host's real windows and refuses its in-flight and new broker connections as GitUnavailable; a commit
/// that fails sends none. The message holds an id only, rides the egress queue behind no tool call, and never anything of
/// the secret.
/// </summary>
[BobcatFeature("A Git connection's revocation")]
public class GitConnectionRevocationSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private const string Token = "ztk-PLAIN-git-task5-Revoke7Qf2Lm9XaB4cD8eG1";
    private const string SecondToken = "ztk-PLAIN-git-task5-RevokeZy9Xw8Vu7Ts6Rq5";
    private const string Login = "jeffcj";
    private const string Kind = "github";
    private const string GitHost = "github.com";

    private Family _people = null!;
    private Guid _org;
    private Guid _first;
    private Guid? _second;
    private RoomId _room;
    private EgressWindow? _window;
    private readonly List<IDisposable> _open = [];

    /// <summary>
    /// Replacing a connection revokes the old id, in the same commit: one ids-only message is handled, the old window's lease
    /// is disposed (its next broker request is GitUnavailable, never signed), and a window that resolves the new id admits
    /// and signs with the new secret.
    /// </summary>
    [BobcatSpec]
    public async Task replacing_a_connection_revokes_the_old_id_and_cuts_its_leases()
    {
        try
        {
            // Given a person who has connected GitHub, and a command window holding a lease for that connection
            await AFamilyWithAConnectedPerson();
            await ACommandWindowHoldsALeaseFor(_first, Token);

            // When the person connects GitHub again
            await ThePersonConnectsGitHubAgain(answers: 200);

            // Then exactly one revocation was handled, ids-only, for the old connection
            ThenExactly("revocations handled", RevocationsHandled(), [_first.ToString()]);
            // And the old window's lease is dead: a new broker request is refused GitUnavailable, not signed
            ANewBrokerRequestOfTheOldWindowIsRefused();
            // And a window resolving the new id admits and signs with the new secret
            await AWindowOfTheNewIdAdmitsAndSigns();
        }
        finally
        {
            foreach (var open in _open) open.Dispose();
        }
    }

    /// <summary>Removing a connection revokes its id: one ids-only message is handled and the window's lease is dead.</summary>
    [BobcatSpec]
    public async Task removing_a_connection_revokes_its_id()
    {
        try
        {
            // Given a person who has connected GitHub, and a command window holding a lease for that connection
            await AFamilyWithAConnectedPerson();
            await ACommandWindowHoldsALeaseFor(_first, Token);

            // When the person removes the connection
            await ThePersonRemovesTheConnection(answers: 204);

            // Then exactly one revocation was handled, ids-only, for the removed connection
            ThenExactly("revocations handled", RevocationsHandled(), [_first.ToString()]);
            // And the window's lease is dead: a new broker request is refused GitUnavailable
            ANewBrokerRequestOfTheOldWindowIsRefused();
        }
        finally
        {
            foreach (var open in _open) open.Dispose();
        }
    }

    /// <summary>A replacement whose commit fails sends no revocation: the old connection still stands, with its secret.</summary>
    [BobcatSpec]
    public async Task a_failed_replacement_commit_emits_no_revocation()
    {
        try
        {
            // Given a person who has connected GitHub, and a commit that deletes a connection failing as a database blip would
            await AFamilyWithAConnectedPerson();
            F.CommitFailure.ArmCommit(u => u.DeletionsFor<Connection>().Any(),
                () => new InvalidOperationException("Test: the store refused this commit."));

            // When the person connects GitHub again
            await ThePersonConnectsGitHubAgain(answers: 500);

            // Then no revocation was handled, and the old connection still stands, its secret opening to the old token
            ThenNone("revocations handled", RevocationsHandled());
            await TheOldConnectionStillStands();
        }
        finally
        {
            F.CommitFailure.Disarm();
            foreach (var open in _open) open.Dispose();
        }
    }

    // ---------------------------------------------------------------- Steps

    [Given("a family of which Jeff has connected GitHub")]
    public async Task AFamilyWithAConnectedPerson()
    {
        _people = await F.FamilyAsync();
        await F.EnablePluginsAsync(_people.Jeff, "github");
        _org = await F.OrgOfAsync(_people.Jeff);
        F.GitHubApi.Answer("/user", 200, """{"login": "jeffcj"}""");
        await WhenRequested("Jeff connects GitHub", _people.Jeff, s => s.Put.Json(new { secret = Token }).ToUrl($"/api/me/git/connections/{Kind}"),
            answers: 200);
        _first = await ThePersonsConnectionId();
        _room = await ThePersonsPrivateRoom();
    }

    [Given("a command window holding a lease for {id}")]
    public async Task ACommandWindowHoldsALeaseFor(Guid id, string secret)
    {
        _window = Keep(await Gate.OpenAsync(Key, new OrgId(_org), _room,
            _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([Lease(id, secret)]), CancellationToken.None));
    }

    [When("the person connects GitHub again, answered {answers}")]
    public Task ThePersonConnectsGitHubAgain(int answers)
    {
        F.GitHubApi.Answer("/user", 200, """{"login": "jeffcj"}""");
        return WhenRequested("Jeff connects GitHub again", _people.Jeff,
            s => s.Put.Json(new { secret = SecondToken }).ToUrl($"/api/me/git/connections/{Kind}"), answers);
    }

    [When("the person removes the connection, answered {answers}")]
    public Task ThePersonRemovesTheConnection(int answers) =>
        WhenRequested("Jeff removes the GitHub connection", _people.Jeff, s => s.Delete.Url($"/api/me/git/connections/{_first}"), answers);

    [Then("a new broker request of the old window is refused GitUnavailable, not signed")]
    public void ANewBrokerRequestOfTheOldWindowIsRefused()
    {
        using var c = Gate.Register(Key);
        ClaimEqual("the broker request's answer", Says(c.Admit(EgressKind.Http, GitHost, 443, overRate: false, maxOpen: 64)), "NO GitUnavailable");
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{GitHost}/octo/repo/info/refs");
        Claim(!c.Sign(request) && request.Headers.Authorization is null, "no credential is attached for a revoked connection");
    }

    [Then("a window of the new id admits and signs with the new secret")]
    public async Task AWindowOfTheNewIdAdmitsAndSigns()
    {
        _second = await ThePersonsConnectionId();
        Claim(_second != _first, "the replacement stands under a new id");
        // The old command's window goes (its connection was revoked); only then is the new id the window's credential.
        _window?.Dispose();
        using var window = await Gate.OpenAsync(Key, new OrgId(_org), _room,
            _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([Lease(_second.Value, SecondToken)]), CancellationToken.None);
        using var c = Gate.Register(Key);
        Claim(c.Admit(EgressKind.Http, GitHost, 443, overRate: false, maxOpen: 64) is null, "the new id's window admits");
        Claim(c.Open().Refused is null, "the connection opens");
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{GitHost}/octo/repo/info/refs");
        Claim(c.Sign(request), "the new lease signs");
        ClaimEqual("the authorization", request.Headers.Authorization!.ToString(),
            $"Basic {Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Login}:{SecondToken}"))}");
    }

    [Then("the old connection still stands, its secret opening to the old token")]
    public async Task TheOldConnectionStillStands()
    {
        ClaimEqual("the standing connection's id", await ThePersonsConnectionId(), _first);
        await using var session = F.Query();
        var connection = (await session.Query<Connection>().Where(c => c.Owner == _people.Jeff && c.Kind == Kind).SingleAsync());
        using var scope = F.Host.Services.CreateScope();
        var secret = await scope.ServiceProvider.GetRequiredService<ConnectionStore>().SecretOfAsync(connection, CancellationToken.None);
        ClaimEqual("the standing connection's secret", secret, Token);
    }

    private IEnumerable<string> RevocationsHandled() =>
        LastAct.Session!.Executed.MessagesOf<GitConnectionRevoked>().Select(m => m.ConnectionId.ToString());

    private async Task<Guid> ThePersonsConnectionId()
    {
        await using var session = F.Query();
        return (await session.Query<Connection>().Where(c => c.Owner == _people.Jeff && c.Kind == Kind).SingleAsync()).Id;
    }

    private async Task<RoomId> ThePersonsPrivateRoom()
    {
        var room = new Room { Id = Guid.NewGuid(), OrgId = _org, Kind = RoomKind.Private, Name = "Private chat", People = [_people.Jeff] };
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Store(room);
        await session.SaveChangesAsync();
        return new RoomId(room.Id);
    }

    private EgressWindows Gate => F.Host.Services.GetRequiredService<EgressWindows>();
    private string Key => WorkspaceKey.ForPerson(_people.Jeff, "helper");
    private T Keep<T>(T open) where T : IDisposable { _open.Add(open); return open; }

    private GitTransportOption Lease(Guid id, string secret) =>
        new(new(Kind, GitHost), Provider, id, new GitConnectionLease(Provider, id, Login, secret));

    private IGitConnectionKind Provider =>
        F.Host.Services.GetRequiredService<IEnumerable<IConnectionKind>>().OfType<IGitConnectionKind>().Single(k => k.Id == Kind);

    private static string Says(EgressAnswer? answer) => answer is null ? "let through" : Encoding.ASCII.GetString(EgressWire.FormatAnswer(answer)).TrimEnd('\n');
}

/// <summary>The revocation message's routing, read on the live runtime: the same durable egress queue as the network cut, one at a
/// time, so a cut waits behind no tool call.</summary>
[Collection("meshstead")]
public class GitConnectionRevokedRoutingTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void the_revocation_goes_to_the_egress_queue()
    {
        var runtime = f.Host.GetRuntime();
        runtime.RoutingFor(typeof(GitConnectionRevoked)).RouteForPublish(new GitConnectionRevoked(Guid.NewGuid()), null)
            .ShouldHaveSingleItem().Destination!.ToString().ShouldBe("local://egress/");
        var queue = runtime.Endpoints.EndpointFor(new Uri("local://egress/")).ShouldNotBeNull();
        queue.Mode.ShouldBe(EndpointMode.Durable);
        queue.MaxDegreeOfParallelism.ShouldBe(1);
    }
}
