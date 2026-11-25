using System.Security.Claims;
using JasperFx.CodeGeneration.Frames;
using Marten;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>The caller middleware: it loads the signed-in person, and no anonymous route takes one.</summary>
[Collection("meshstead")]
public class CallerMiddlewareTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Mapped(HttpChain Chain, bool AnonymousByMetadata)
    {
        public string Name => $"{string.Join(",", Chain.HttpMethods)} {Chain.RoutePattern!.RawText}";
    }

    /// <summary>The calls Wolverine wove into <paramref name="chain"/> before its method (its class's before-methods as Wolverine found them, and any middleware).</summary>
    private static IEnumerable<MethodCall> WovenBefore(HttpChain chain) => chain.Middleware.OfType<MethodCall>();

    /// <summary>A woven call or the method itself has a <see cref="Person"/> parameter.</summary>
    private static bool TakesAPerson(HttpChain chain) =>
        WovenBefore(chain).Append(chain.Method).Any(m => m.Method.GetParameters().Any(p => p.ParameterType == typeof(Person)));

    /// <summary>A woven call creates a <see cref="Person"/>: the caller middleware's, or a loader's (a tuple element included).</summary>
    private static bool SuppliesAPerson(HttpChain chain) =>
        WovenBefore(chain).Any(m => m.Creates.Any(v => v.VariableType == typeof(Person)));

    private static IEnumerable<string> AnonymousTakingAPerson(IEnumerable<Mapped> chains) =>
        chains.Where(c => c.AnonymousByMetadata && TakesAPerson(c.Chain)).Select(c => c.Name);

    private List<Mapped> Chains() => f.Host.Services.GetServices<EndpointDataSource>()
        .SelectMany(s => s.Endpoints)
        .Select(e => (Chain: e.Metadata.GetMetadata<HttpChain>(), Anonymous: e.Metadata.GetMetadata<IAllowAnonymous>() is not null))
        .Where(x => x.Chain is not null)
        .GroupBy(x => x.Chain!)
        .Select(g => new Mapped(g.Key, g.Any(x => x.Anonymous)))
        .ToList();

    [Fact]
    public void no_route_the_metadata_calls_anonymous_takes_a_person()
    {
        // Nobody is signed in on an anonymous route, so there is no caller to load: any Person it took would be built blank.
        AnonymousTakingAPerson(Chains()).ToList().ShouldBeEmpty("these anonymous routes take a Person, which can only be blank:\n");
    }

    [Fact]
    public void every_chain_that_takes_a_person_is_handed_one() =>
        Chains().Where(c => TakesAPerson(c.Chain) && !SuppliesAPerson(c.Chain)).Select(c => c.Name).ToList().ShouldBeEmpty(
            "these chains take a Person that nothing supplies; Wolverine builds it blank (new Person(), empty ids):\n");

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

        // A person removed after authorization read it: the failure the hand load (CurrentPerson.LoadCallerAsync, folded into the
        // middleware in Task 1.4) always gave, with the same words.
        await using (var q = f.Query())
        {
            var gone = Principal(Guid.NewGuid());
            (await Should.ThrowAsync<UnauthorizedAccessException>(() => CallerMiddleware.LoadAsync(gone, q, CancellationToken.None)))
                .Message.ShouldBe("Caller is not a person in this org.");

            // No person claim at all (the name alone, as some sign-ins carry): never anyone.
            var nameOnly = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, member.ToString("N"))], "test"));
            (await Should.ThrowAsync<UnauthorizedAccessException>(() => CallerMiddleware.LoadAsync(nameOnly, q, CancellationToken.None)))
                .Message.ShouldBe("No authenticated person.");
        }
    }
}
