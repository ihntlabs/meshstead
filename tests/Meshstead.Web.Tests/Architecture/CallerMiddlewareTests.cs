using System.Reflection;
using System.Security.Claims;
using JasperFx.CodeGeneration.Frames;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// <see cref="CallerMiddleware.AppliesTo"/> on chains built from the endpoint shapes it must tell apart (Wolverine's
/// <see cref="HttpChain.ChainFor{T}"/>, which honours the attributes, as the graph does). The classes below are not in the app:
/// discovery is pinned to <c>Meshstead.Web</c>, so they exist only as chains here.
/// </summary>
public class CallerMiddlewarePredicateTests
{
    public class TakesTheCallerInItsMethod { [WolverinePost("/fixture/method")] public void Post([NotBody] Person caller) { } }

    public class TakesTheCallerInItsLoader
    {
        public static ProblemDetails LoadAsync([NotBody] Person caller) => WolverineContinue.NoProblems;
        [WolverinePost("/fixture/loader")] public void Post() { }
    }

    public class TakesTheCallerInItsValidate
    {
        public static ProblemDetails Validate([NotBody] Person caller) => WolverineContinue.NoProblems;
        [WolverineGet("/fixture/validate")] public string Get() => "";
    }

    public class TakesNoCaller { [WolverinePost("/fixture/none")] public void Post() { } }

    public class AnonymousMethod { [AllowAnonymous, WolverinePost("/fixture/anonymous")] public void Post([NotBody] Person caller) { } }

    [AllowAnonymous]
    public class AnonymousClass { [WolverinePost("/fixture/anonymous-class")] public void Post([NotBody] Person caller) { } }

    /// <summary>Today's rollout shape: the loader reads the caller itself and hands it on (<c>RoomAccess.ManagedAsync(user)</c>).</summary>
    public class SuppliesItsOwnCallerInATuple
    {
        public static Task<(IResult, Room?, Person)> LoadAsync() => throw new NotSupportedException();
        [WolverinePost("/fixture/own-tuple")] public void Post([NotBody] Person caller) { }
    }

    /// <summary>CreateSharedRoom's shape: the loader returns the caller alone.</summary>
    public class SuppliesItsOwnCallerAlone
    {
        public static Task<Person> LoadAsync() => throw new NotSupportedException();
        [WolverinePost("/fixture/own-alone")] public void Post([NotBody] Person caller) { }
    }

    public class SuppliesItsOwnCallerSync
    {
        public static Person Load() => throw new NotSupportedException();
        [WolverinePost("/fixture/own-sync")] public void Post([NotBody] Person caller) { }
    }

    public class SuppliesItsOwnCallerInAValueTask
    {
        public static ValueTask<Person> BeforeAsync() => throw new NotSupportedException();
        [WolverinePost("/fixture/own-valuetask")] public void Post([NotBody] Person caller) { }
    }

    /// <summary>A tuple of more than seven carries the rest in its eighth element.</summary>
    public class SuppliesItsOwnCallerInALongTuple
    {
        // Distinct types: Wolverine refuses a before-method that creates two values of one type.
        public static (ProblemDetails, int, long, short, byte, string, Guid, Person) Validate() => throw new NotSupportedException();
        [WolverinePost("/fixture/own-long")] public void Post([NotBody] Person caller) { }
    }

    /// <summary>A Validate that hands on its own decision (the skill acts' shape): a Person beside the answer.</summary>
    public class SuppliesItsOwnCallerFromValidate
    {
        public static (ProblemDetails, Person?) Validate() => throw new NotSupportedException();
        [WolverinePost("/fixture/own-validate")] public void Post([NotBody] Person caller) { }
    }

    private static HttpChain Chain<T>(System.Linq.Expressions.Expression<Action<T>> method) => HttpChain.ChainFor(method);

    [Fact]
    public void it_applies_to_a_signed_in_chain_that_takes_the_caller_and_loads_none_itself()
    {
        CallerMiddleware.AppliesTo(Chain<TakesTheCallerInItsMethod>(x => x.Post(null!))).ShouldBeTrue("the method takes the caller");
        CallerMiddleware.AppliesTo(Chain<TakesTheCallerInItsLoader>(x => x.Post())).ShouldBeTrue("its LoadAsync takes the caller");
        CallerMiddleware.AppliesTo(Chain<TakesTheCallerInItsValidate>(x => x.Get())).ShouldBeTrue("its Validate takes the caller");
    }

    [Fact]
    public void it_never_applies_to_an_anonymous_chain()
    {
        // The read would throw for a caller who is not signed in: an anonymous route must never load one.
        CallerMiddleware.AppliesTo(Chain<AnonymousMethod>(x => x.Post(null!))).ShouldBeFalse("[AllowAnonymous] on the method");
        CallerMiddleware.AppliesTo(Chain<AnonymousClass>(x => x.Post(null!))).ShouldBeFalse("[AllowAnonymous] on the class");
        CallerMiddleware.IsAnonymous(Chain<AnonymousMethod>(x => x.Post(null!))).ShouldBeTrue();
        CallerMiddleware.IsAnonymous(Chain<AnonymousClass>(x => x.Post(null!))).ShouldBeTrue();
        CallerMiddleware.IsAnonymous(Chain<TakesTheCallerInItsMethod>(x => x.Post(null!))).ShouldBeFalse("control: a signed-in chain");
    }

    [Fact]
    public void it_does_not_apply_where_nothing_takes_the_caller()
    {
        // An authenticated route that never needs a caller (the provider list) would read one for nothing.
        CallerMiddleware.AppliesTo(Chain<TakesNoCaller>(x => x.Post())).ShouldBeFalse();
    }

    [Fact]
    public void during_the_rollout_it_does_not_apply_where_the_chain_supplies_its_own_caller()
    {
        // Two values of one type in one chain are two locals of one name: the chain would not compile (CS0128).
        foreach (var (name, chain) in new[]
        {
            ("a tuple from LoadAsync", Chain<SuppliesItsOwnCallerInATuple>(x => x.Post(null!))),
            ("Task<Person> from LoadAsync", Chain<SuppliesItsOwnCallerAlone>(x => x.Post(null!))),
            ("Person from Load", Chain<SuppliesItsOwnCallerSync>(x => x.Post(null!))),
            ("ValueTask<Person> from BeforeAsync", Chain<SuppliesItsOwnCallerInAValueTask>(x => x.Post(null!))),
            ("the eighth element of a long tuple from Validate", Chain<SuppliesItsOwnCallerInALongTuple>(x => x.Post(null!))),
            ("a Person? beside a Validate's answer", Chain<SuppliesItsOwnCallerFromValidate>(x => x.Post(null!))),
        })
        {
            CallerMiddleware.TakesTheCaller(chain).ShouldBeTrue($"control, {name}: the method takes the caller");
            CallerMiddleware.SuppliesItsOwnCaller(chain.Method.HandlerType).ShouldBeTrue(name);
            CallerMiddleware.AppliesTo(chain).ShouldBeFalse(name);
        }
        CallerMiddleware.SuppliesItsOwnCaller(typeof(TakesTheCallerInItsLoader)).ShouldBeFalse("control: a loader that takes the caller supplies none");
    }
}

/// <summary>
/// The caller middleware in the app's own graph: where it is woven, read against the endpoint metadata the authorization middleware
/// reads (<see cref="IAllowAnonymous"/>, as <see cref="EndpointAuthorizationTests"/> does), so the predicate's idea of "anonymous"
/// (the attribute on the method or the class) cannot drift from the routes that really are anonymous: a route made anonymous
/// by convention would carry the middleware, which throws for a caller who is not signed in. And the middleware itself: it reads
/// the caller from the principal only, once, as <see cref="CurrentPerson.LoadCallerAsync"/> always has.
/// </summary>
[Collection("meshstead")]
public class CallerMiddlewareTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// The chains the middleware is on: the files Task 1.3 has converted (their hand <c>LoadCallerAsync</c> gave way to a
    /// <c>[NotBody] Person</c>). Each folder PR adds its routes here.
    /// </summary>
    private static readonly string[] Converted = [];

    private sealed record Mapped(HttpChain Chain, bool AnonymousByMetadata)
    {
        public string Name => $"{string.Join(",", Chain.HttpMethods)} {Chain.RoutePattern!.RawText}";
        public bool HasCaller => Chain.Middleware.OfType<MethodCall>().Any(m => m.HandlerType == typeof(CallerMiddleware));
    }

    private List<Mapped> Chains() => f.Host.Services.GetServices<EndpointDataSource>()
        .SelectMany(s => s.Endpoints)
        .Select(e => (Chain: e.Metadata.GetMetadata<HttpChain>(), Anonymous: e.Metadata.GetMetadata<IAllowAnonymous>() is not null))
        .Where(x => x.Chain is not null)
        .GroupBy(x => x.Chain!)
        .Select(g => new Mapped(g.Key, g.Any(x => x.Anonymous)))
        .ToList();

    [Fact]
    public void the_middleware_is_on_exactly_the_converted_chains_and_never_on_a_route_the_metadata_calls_anonymous()
    {
        var chains = Chains();
        chains.Count.ShouldBeGreaterThan(60, "control: the graph was found");
        chains.Where(c => c.AnonymousByMetadata).Select(c => c.Name).ShouldContain("GET /api/setup/status", "control: a known anonymous route reads as anonymous");

        // The predicate reads anonymity as the authorization middleware does: no route anonymous by metadata alone.
        chains.Where(c => CallerMiddleware.IsAnonymous(c.Chain) != c.AnonymousByMetadata)
            .Select(c => $"{c.Name}: metadata says {(c.AnonymousByMetadata ? "anonymous" : "signed in")}, the predicate the opposite")
            .ToList().ShouldBeEmpty("the predicate and the endpoint metadata disagree about who may call these:\n");

        chains.Where(c => c.AnonymousByMetadata && c.HasCaller).Select(c => c.Name).ToList()
            .ShouldBeEmpty("an anonymous route must never load a caller:\n");

        // Woven where the predicate says, and that is the converted set.
        chains.Where(c => c.HasCaller != CallerMiddleware.AppliesTo(c.Chain)).Select(c => c.Name).ToList()
            .ShouldBeEmpty("the middleware is woven where the predicate does not say, or missing where it does:\n");
        chains.Where(c => c.HasCaller).Select(c => c.Name).Order(StringComparer.Ordinal)
            .ShouldBe(Converted.Order(StringComparer.Ordinal), "the chains carrying the caller middleware changed; if meant, update Converted");
    }

    [Fact]
    public void the_rollout_bridge_holds_back_the_chains_that_still_load_their_own_caller()
    {
        var archive = Chains().Single(c => c.Chain.Method.HandlerType == typeof(ArchiveRoomEndpoint));
        CallerMiddleware.TakesTheCaller(archive.Chain).ShouldBeTrue("control: ArchiveRoom's Post takes the Person its loader hands on");
        CallerMiddleware.SuppliesItsOwnCaller(typeof(ArchiveRoomEndpoint)).ShouldBeTrue("ArchiveRoom's LoadAsync returns (IResult, Room?, Person)");
        archive.HasCaller.ShouldBeFalse("a second Person local would not compile");
    }

    [Fact]
    public void the_middleware_reads_the_caller_from_the_principal_alone()
    {
        // Every parameter of a middleware method is bound as an endpoint's is: a Guid or a string would come from the route or
        // the query string, so a caller could name someone else. Only the principal (authenticated) says who is acting.
        string[] conventional = ["Before", "BeforeAsync", "Load", "LoadAsync", "Validate", "ValidateAsync", "After", "AfterAsync", "PostProcess", "PostProcessAsync", "Finally", "FinallyAsync"];
        var methods = typeof(CallerMiddleware).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => conventional.Contains(m.Name)).ToList();
        methods.Select(m => $"{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})")
            .ShouldBe(["Task`1 LoadAsync(ClaimsPrincipal, IQuerySession, CancellationToken)"]);
        methods.Single().ReturnType.ShouldBe(typeof(Task<Person>));
    }

    private static ClaimsPrincipal Principal(Guid person) =>
        new(new ClaimsIdentity([new Claim(ClaimsPrincipalExtensions.PersonClaim, person.ToString())], "test"));

    [Fact]
    public async Task the_middleware_loads_the_signed_in_person_and_fails_as_the_hand_call_does()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        var reads = new QueryCounter();
        await using (var q = f.Query())
        {
            q.Logger = reads;
            (await CallerMiddleware.LoadAsync(Principal(member), q, CancellationToken.None)).Id.ShouldBe(member);
            (await CallerMiddleware.LoadAsync(Principal(admin), q, CancellationToken.None)).Id.ShouldBe(admin, "control: a second person is told apart");
        }
        reads.Commands.ShouldBe(2, "one read per call: the caller's person");

        // A person removed after authorization read it: the same failure, with the same words, as LoadCallerAsync.
        await using (var q = f.Query())
        {
            var gone = Principal(Guid.NewGuid());
            var viaMiddleware = await Should.ThrowAsync<UnauthorizedAccessException>(() => CallerMiddleware.LoadAsync(gone, q, CancellationToken.None));
            var byHand = await Should.ThrowAsync<UnauthorizedAccessException>(() => q.LoadCallerAsync(gone, CancellationToken.None));
            viaMiddleware.Message.ShouldBe(byHand.Message);

            // No person claim at all (the name alone, as some sign-ins carry): never anyone.
            var nameOnly = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, member.ToString("N"))], "test"));
            await Should.ThrowAsync<UnauthorizedAccessException>(() => CallerMiddleware.LoadAsync(nameOnly, q, CancellationToken.None));
        }
    }
}
