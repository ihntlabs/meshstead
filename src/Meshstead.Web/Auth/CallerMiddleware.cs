using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Middleware;

namespace Meshstead.Web.Auth;

/// <summary>
/// Loads the caller's <see cref="Person"/> once per request and hands it to the endpoint: its own <c>LoadAsync</c>, its
/// <c>Validate</c> and its method take it as a <c>[NotBody] Person caller</c> parameter, in place of a hand
/// <see cref="CurrentPerson.LoadCallerAsync"/> (skill wolverine-handlers-middleware, "Static middleware" and "Passing data from
/// middleware to handlers"). Registered once, in <c>MapWolverineEndpoints</c>, with <see cref="AppliesTo"/> as its predicate
/// (same skill, "Applying middleware / For HTTP endpoints", by predicate). It runs first in the endpoint's delegate, which runs
/// only once ASP.NET's authorization has passed, so the person exists unless it was removed in between; that throws exactly as
/// the hand call always has (a 500, as before).
/// </summary>
public static class CallerMiddleware
{
    /// <summary>The caller, from the authenticated principal alone: never a route, query or body value.</summary>
    public static Task<Person> LoadAsync(ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.LoadCallerAsync(user, ct);

    /// <summary>
    /// Where the middleware is woven: a signed-in chain (<see cref="IsAnonymous"/>) that takes the caller
    /// (<see cref="TakesTheCaller"/>) and, while the rollout runs, does not load one itself (<see cref="SuppliesItsOwnCaller"/>).
    /// Only chains that take a <see cref="Person"/> pay the read, so an authenticated route that needs no caller (the provider
    /// list) reads none. The other documented way, a <c>[Middleware(typeof(CallerMiddleware))]</c> on each class (skill
    /// wolverine-handlers-middleware, "By attribute"), needs no reflection but is one more attribute on every endpoint file, and
    /// one forgotten is a hand load nobody sees.
    /// </summary>
    /// <remarks>
    /// Leaving a chain out is not a loud failure: a chain that takes a <c>[NotBody] Person</c> that nothing supplies compiles,
    /// starts and runs with a blank caller (<c>new Meshstead.Orgs.Person()</c>, empty ids). The guard is
    /// <c>CallerMiddlewareTests</c>: every chain that takes a Person has this middleware or loads its own, no anonymous route
    /// takes one, and no generated chain builds a blank one.
    /// </remarks>
    public static bool AppliesTo(HttpChain chain) =>
        !IsAnonymous(chain) && TakesTheCaller(chain) && !SuppliesItsOwnCaller(chain);

    /// <summary>
    /// <c>[AllowAnonymous]</c> on the method or its class, which is what <see cref="Wolverine.Configuration.IChain.HasAttribute{T}"/>
    /// reads. It does not read endpoint metadata, so a route made anonymous by convention would not be seen; the graph test
    /// (<c>CallerMiddlewareTests</c>) holds this to the metadata the authorization middleware reads.
    /// </summary>
    public static bool IsAnonymous(HttpChain chain) => chain.HasAttribute<AllowAnonymousAttribute>();

    /// <summary>
    /// The before-methods Wolverine runs for <paramref name="chain"/> from its own class, found the way Wolverine finds them:
    /// the conventional names (skill wolverine-handlers-middleware, "Lifecycle method naming") and any
    /// <c>[WolverineBefore]</c> method, less <c>[WolverineIgnore]</c> and any scoped to message handlers only (same skill,
    /// "MiddlewareScoping").
    /// </summary>
    private static IEnumerable<MethodInfo> BeforeMethods(HttpChain chain) =>
        MiddlewarePolicy.FilterMethods<WolverineBeforeAttribute>(chain, chain.Method.HandlerType.GetMethods(), MiddlewarePolicy.BeforeMethodNames);

    /// <summary>The chain's method, or a before-method of its class, has a <see cref="Person"/> parameter.</summary>
    public static bool TakesTheCaller(HttpChain chain) =>
        BeforeMethods(chain).Append(chain.Method.Method)
            .Any(m => m.GetParameters().Any(p => p.ParameterType == typeof(Person)));

    /// <summary>
    /// The rollout bridge: a before-method of <paramref name="chain"/>'s class returns a <see cref="Person"/> (bare, in a
    /// <see cref="Task{T}"/>/<see cref="ValueTask{T}"/>, or as an element of a tuple). Such a class still loads its caller by hand
    /// (<c>RoomAccess.ManagedAsync(user)</c> and its siblings), and two values of one type in one chain are two locals of one name:
    /// the chain does not compile (CS0128). So each file takes the middleware as Task 1.3 converts it, with no change here.
    /// Task 1.4 removes this clause, with an architecture test that no before-method returns a <see cref="Person"/>.
    /// </summary>
    public static bool SuppliesItsOwnCaller(HttpChain chain) =>
        BeforeMethods(chain).Any(m => Elements(Unwrapped(m.ReturnType)).Contains(typeof(Person)));

    private static Type Unwrapped(Type t) =>
        t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Task<>) || t.GetGenericTypeDefinition() == typeof(ValueTask<>))
            ? t.GetGenericArguments()[0]
            : t;

    // A ValueTuple of more than seven carries the rest in its eighth argument.
    private static IEnumerable<Type> Elements(Type t) =>
        t.IsValueType && typeof(ITuple).IsAssignableFrom(t) ? t.GetGenericArguments().SelectMany((e, i) => i == 7 ? Elements(e) : [e]) : [t];
}
