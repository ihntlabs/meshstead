using System.Reflection;
using System.Runtime.CompilerServices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.Skills;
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
        .Select(t => (Type: t, Load: t.GetMethod("LoadAsync", BindingFlags.Public | BindingFlags.Static)))
        .Where(x => x.Load is not null)
        .Select(x => new Endpoint(x.Type, [.. Loaded(x.Load!.ReturnType), .. Validated(x.Type)], Takers(x.Type)))
        .ToList();

    /// <summary>
    /// What a <c>Validate*</c> supplies beside its answer (Wolverine hands a before-method's returned values on as it does the
    /// loader's): the elements of a tuple it returns, less the <see cref="IResult"/> or <see cref="ProblemDetails"/> that decides.
    /// </summary>
    private static IEnumerable<Type> Validated(Type endpoint) =>
        Takers(endpoint).Where(m => m.Name.StartsWith("Validate", StringComparison.Ordinal))
            .SelectMany(m => Loaded(m.ReturnType))
            .Where(t => t != typeof(void) && t != typeof(Task) && t != typeof(ProblemDetails));

    /// <summary>
    /// What a loader supplies: the elements of the tuple it returns, or the one value it returns (<c>CreateSharedRoom</c>'s
    /// caller), less the <see cref="IResult"/> or <see cref="ProblemDetails"/> that only decides whether the chain goes on. A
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

    // Wolverine runs a public static method by these names before the endpoint method, and its values bind like LoadAsync's:
    // Wolverine's own before-method names, less the Validate* this rule reads as takers.
    private static readonly string[] LoaderNames = MiddlewarePolicy.BeforeMethodNames.Where(n => !n.StartsWith("Validate", StringComparison.Ordinal)).ToArray();

    /// <summary>The number of endpoints with a loader today. Adding or removing one is a change to this rule's reach: update it.</summary>
    private const int EndpointCount = 20;

    private static Endpoint Named(Type type) =>
        Endpoints.SingleOrDefault(e => e.Type == type).ShouldNotBeNull($"{type.Name} has a LoadAsync but the rule did not find it");

    [Fact]
    public void every_value_a_loader_supplies_is_taken_with_not_body()
    {
        Endpoints.ShouldNotBeEmpty("no endpoint with a LoadAsync found; the rule would pass vacuously");
        Endpoints.Count.ShouldBe(EndpointCount, "the number of endpoints with a LoadAsync changed; if that is meant, update EndpointCount");

        // Discovery: every loader on an HTTP endpoint is one this rule reads (a LoadAsync on a type named *Endpoint). A Load, a
        // Before or BeforeAsync, or a LoadAsync on a class named otherwise, would drop out of the rule silently.
        HttpTypes.ShouldContain(typeof(RenameRoomEndpoint), "the HTTP endpoints were not found; the discovery guard would pass vacuously");
        HttpTypes.SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => LoaderNames.Contains(m.Name))
                .Where(m => m.Name != "LoadAsync" || !Endpoints.Any(e => e.Type == t))
                .Select(m => $"{t.Name}.{m.Name}"))
            .ToList().ShouldBeEmpty("These loaders are not read by the rule; name the method LoadAsync and the class *Endpoint, or teach the rule:\n");

        // Every loader supplies something: an unwrapping that missed a shape would leave its endpoint checking nothing.
        Endpoints.Where(e => e.Loaded.Count == 0).Select(e => e.Type.Name).ToList().ShouldBeEmpty("these loaders supply nothing the rule can see:\n");

        // Known positive: rename's loader supplies the room and the caller, and its PUT takes both.
        var rename = Named(typeof(RenameRoomEndpoint));
        rename.Loaded.ShouldBe([typeof(Room), typeof(Person)], ignoreOrder: true);
        rename.Taken().Select(t => t.ToString()).ShouldBe(["RenameRoomEndpoint.Put(Room room)", "RenameRoomEndpoint.Put(Person caller)"], ignoreOrder: true);

        // A Validate is checked too, and a loader's third and fourth values (a record of later reads) are as well.
        Named(typeof(SetRoomPeopleEndpoint)).Taken().Select(t => t.ToString())
            .ShouldContain("SetRoomPeopleEndpoint.Validate(OrgPeople org)");

        // The single-value path: CreateSharedRoom's loader returns the caller alone, and both methods that take it are checked.
        Named(typeof(CreateSharedRoomEndpoint)).Taken().Select(t => t.ToString())
            .ShouldBe(["CreateSharedRoomEndpoint.ValidateAsync(Person caller)", "CreateSharedRoomEndpoint.Post(Person caller)"], ignoreOrder: true);

        // Known exemption: the body. SetRoomPeople's Validate and PUT take the request's RoomPeople, which the loader also reads but
        // does not supply; it must stay bindable from the body, so the rule asks nothing of it.
        var people = Named(typeof(SetRoomPeopleEndpoint));
        people.Takers.Select(m => m.Name).ShouldBe(["Validate", "Put"], ignoreOrder: true);
        people.Loaded.ShouldNotContain(typeof(RoomPeople));
        people.Taken().ShouldNotContain(t => t.Parameter.ParameterType == typeof(RoomPeople));

        // A Validate's own values are checked too: Undo's and Share's Validate hand their one decision to the method.
        Named(typeof(UndoSkillChangeEndpoint)).Taken().Select(t => t.ToString()).ShouldContain("UndoSkillChangeEndpoint.Post(SkillChange write)");
        Named(typeof(ShareSkillEndpoint)).Taken().Select(t => t.ToString()).ShouldContain("ShareSkillEndpoint.Post(SkillChange write)");

        // The IResult decides whether the chain goes on; it is never taken again.
        Endpoints.ShouldAllBe(e => !e.Loaded.Contains(typeof(IResult)));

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

    /// <summary>The shape the rule below must catch: a caller taken without <see cref="NotBodyAttribute"/>, in a loader, a <c>[WolverineBefore]</c> and the method.</summary>
    public static class UnmarkedCallerFixture
    {
        public static ProblemDetails LoadAsync(Person caller) => WolverineContinue.NoProblems;
        [WolverineBefore] public static void Gate(Person caller) { }
        [WolverinePost("/fixture/unmarked")] public static void Post([NotBody] Person caller, Person other) { }
    }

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
        taken.Select(t => t.Name).ShouldContain("RenameRoomEndpoint.Put(Person caller)", "control: the endpoints' callers were found");

        // Control: the rule reports a caller taken without [NotBody], in a loader and in the method, and passes one taken with it.
        PersonsTaken([typeof(UnmarkedCallerFixture)]).ShouldBe(
            [("UnmarkedCallerFixture.LoadAsync(Person caller)", false), ("UnmarkedCallerFixture.Gate(Person caller)", false),
             ("UnmarkedCallerFixture.Post(Person caller)", true), ("UnmarkedCallerFixture.Post(Person other)", false)],
            ignoreOrder: true);

        taken.Where(t => !t.Marked).Select(t => t.Name).ToList().ShouldBeEmpty(
            "A Person an endpoint takes must carry [NotBody]: it is the caller, never the request body:\n");
    }

    /// <summary>
    /// What a request can bind by name, from the route, the query string or a header: an enum, a primitive (a number, a bool), a
    /// string, a <see cref="Guid"/>, a <see cref="DateTimeOffset"/>, or any type with a static <c>TryParse</c>; nullable or not.
    /// </summary>
    private static bool BindsFromTheRequest(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return t.IsEnum || t.IsPrimitive || t == typeof(string) || t == typeof(Guid) || t == typeof(DateTimeOffset)
            || t.GetMethods(BindingFlags.Public | BindingFlags.Static).Any(m => m.Name == "TryParse");
    }

    /// <summary>
    /// No loader supplies a value of a type a request can bind by name (the plan's rule: never return an enum, a string, a Guid, a
    /// number or a bool from Load). A parameter of such a type can be read from a route or query value of its name instead of the
    /// loaded one, and <see cref="NotBodyAttribute"/>, which only keeps a parameter from being the body, says nothing about that:
    /// a loaded id or flag travels inside a record.
    /// </summary>
    [Fact]
    public void no_loader_supplies_a_value_a_request_can_bind()
    {
        BindsFromTheRequest(typeof(Guid)).ShouldBeTrue("control: the check sees a Guid");
        BindsFromTheRequest(typeof(OrgRole?)).ShouldBeTrue("control: the check sees a nullable enum");
        BindsFromTheRequest(typeof(Room)).ShouldBeFalse("control: a document is not bound by name");

        Endpoints.SelectMany(e => e.Loaded.Where(BindsFromTheRequest).Select(t => $"{e.Type.Name}: {t.Name}")).ToList().ShouldBeEmpty(
            "A loader must not supply an enum, a string, a Guid, a number, a bool or a parseable value; put it in a record:\n");
    }
}
