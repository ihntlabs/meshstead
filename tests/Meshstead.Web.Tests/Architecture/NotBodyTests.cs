using System.Reflection;
using System.Runtime.CompilerServices;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Middleware;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// Every value an endpoint's <c>LoadAsync</c> (or its <c>Validate*</c>, which hands the skill acts' decision on) supplies carries
/// <see cref="NotBodyAttribute"/> wherever the endpoint takes it again: in each <c>Validate*</c> method and in the <c>[Wolverine*]</c> method. Without it, Wolverine takes the first concrete,
/// non-service parameter of a non-GET chain as the JSON body, and the loaded room or caller is then read from the request.
/// In a chain that has a body the generated code is the same with or without it, so no request can prove it is there: this
/// rule is its only guard there.
/// </summary>
public class NotBodyTests
{
    /// <summary>One parameter of a <c>Validate*</c> or <c>[Wolverine*]</c> method whose type <c>LoadAsync</c> supplies.</summary>
    private sealed record Taken(Type Endpoint, MethodInfo Method, ParameterInfo Parameter)
    {
        public bool Marked => Parameter.GetCustomAttribute<NotBodyAttribute>() is not null;
        public override string ToString() => $"{Endpoint.Name}.{Method.Name}({Parameter.ParameterType.Name} {Parameter.Name})";
    }

    private sealed record Endpoint(Type Type, IReadOnlyList<Type> Loaded, IReadOnlyList<MethodInfo> Takers)
    {
        public IEnumerable<Taken> Taken() => Takers.SelectMany(m => m.GetParameters()
            .Where(p => Loaded.Contains(p.ParameterType))
            .Select(p => new Taken(Type, m, p)));
    }

    private static readonly IReadOnlyList<Endpoint> Endpoints = typeof(Program).Assembly.GetTypes()
        .Where(t => t.Name.EndsWith("Endpoint", StringComparison.Ordinal))
        .Select(EndpointOf)
        .OfType<Endpoint>()
        .ToList();

    /// <summary>The rule's view of <paramref name="type"/>: what its <c>LoadAsync</c> and <c>Validate*</c> supply, and who takes it; null without a <c>LoadAsync</c>.</summary>
    private static Endpoint? EndpointOf(Type type) =>
        type.GetMethod("LoadAsync", BindingFlags.Public | BindingFlags.Static) is { } load
            ? new Endpoint(type, [.. Loaded(load.ReturnType), .. Validated(type)], Takers(type))
            : null;

    /// <summary>
    /// What a <c>Validate*</c> supplies beside its answer (Wolverine hands a before-method's returned values on as it does the
    /// loader's): the elements of a tuple it returns, less the <see cref="IResult"/> or <see cref="ProblemDetails"/> that decides.
    /// </summary>
    private static IEnumerable<Type> Validated(Type endpoint) =>
        Takers(endpoint).Where(m => m.Name.StartsWith("Validate", StringComparison.Ordinal))
            .SelectMany(m => Loaded(m.ReturnType))
            .Where(t => t != typeof(void) && t != typeof(Task) && t != typeof(ProblemDetails));

    /// <summary>
    /// What a loader supplies: the elements of the tuple it returns, or the one value it returns, less the <see cref="IResult"/> or <see cref="ProblemDetails"/> that only decides whether the chain goes on. A
    /// nullable reference element (<c>Room?</c>) is the same runtime type as the parameter that takes it.
    /// </summary>
    private static IReadOnlyList<Type> Loaded(Type returned)
    {
        var value = returned.IsGenericType && (returned.GetGenericTypeDefinition() == typeof(Task<>) || returned.GetGenericTypeDefinition() == typeof(ValueTask<>))
            ? returned.GetGenericArguments()[0]
            : returned;
        return Elements(value).Where(e => e != typeof(IResult) && e != typeof(ProblemDetails)).ToList();
    }

    // A ValueTuple of more than seven carries the rest in its eighth argument.
    private static IEnumerable<Type> Elements(Type value) =>
        value.IsValueType && typeof(ITuple).IsAssignableFrom(value)
            ? value.GetGenericArguments().SelectMany((e, i) => i == 7 ? Elements(e) : [e])
            : [value];

    private static IReadOnlyList<MethodInfo> Takers(Type endpoint) =>
        endpoint.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name.StartsWith("Validate", StringComparison.Ordinal) || m.GetCustomAttributes<WolverineHttpMethodAttribute>().Any())
            .ToList();

    /// <summary>Every type with a <c>[Wolverine*]</c> method: the HTTP endpoints, whatever they are called.</summary>
    private static readonly IReadOnlyList<Type> HttpTypes = typeof(Program).Assembly.GetTypes()
        .Where(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static).Any(m => m.GetCustomAttributes<WolverineHttpMethodAttribute>().Any()))
        .ToList();

    [Fact]
    public void every_value_a_loader_supplies_is_taken_with_not_body()
    {
        Endpoints.SelectMany(e => e.Taken()).Where(t => !t.Marked).Select(t => t.ToString()).ToList().ShouldBeEmpty(
            "A value LoadAsync supplies must be taken with [NotBody], or a non-GET chain without a body type reads it from the request:\n");
    }

    /// <summary>
    /// Every <see cref="Person"/> parameter of a before-method (Wolverine's <see cref="MiddlewarePolicy.BeforeMethodNames"/>, or
    /// any method marked <see cref="WolverineBeforeAttribute"/>) or a <c>[Wolverine*]</c> method of
    /// <paramref name="types"/>, as "Type.Method(Person name)", and whether it carries <see cref="NotBodyAttribute"/>.
    /// </summary>
    private static List<(string Name, bool Marked)> PersonsTaken(IEnumerable<Type> types) => types
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => MiddlewarePolicy.BeforeMethodNames.Contains(m.Name) || m.GetCustomAttribute<WolverineBeforeAttribute>() is not null
                || m.GetCustomAttributes<WolverineHttpMethodAttribute>().Any())
            .SelectMany(m => m.GetParameters().Where(p => p.ParameterType == typeof(Person))
                .Select(p => ($"{t.Name}.{m.Name}(Person {p.Name})", p.GetCustomAttribute<NotBodyAttribute>() is not null))))
        .ToList();

    /// <summary>
    /// The caller is never the request's: it is the caller middleware's (<c>CallerMiddleware</c>, from the principal) or, until the
    /// rollout ends, the class's own loader's. The rule above sees only what the class's own loaders return, so a Person the
    /// middleware supplies is checked here: every Person an HTTP endpoint takes, in a before-method or the method, carries
    /// <see cref="NotBodyAttribute"/>. Without it a bodyless POST or PUT does not start ("It's not currently legal in Wolverine to
    /// return ... the request type for an HTTP chain from middleware"), and in a chain with a body nothing shows it is missing.
    /// </summary>
    [Fact]
    public void every_person_an_endpoint_takes_is_taken_with_not_body()
    {
        var taken = PersonsTaken(HttpTypes);
        taken.Where(t => !t.Marked).Select(t => t.Name).ToList().ShouldBeEmpty(
            "A Person an endpoint takes must carry [NotBody]: it is the caller, never the request body:\n");
    }
}
