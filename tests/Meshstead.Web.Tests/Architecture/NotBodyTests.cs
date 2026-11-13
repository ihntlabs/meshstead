using System.Reflection;
using System.Runtime.CompilerServices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// Every value an endpoint's <c>LoadAsync</c> supplies carries <see cref="NotBodyAttribute"/> wherever the endpoint takes it
/// again: in each <c>Validate*</c> method and in the <c>[Wolverine*]</c> method. Without it, Wolverine takes the first concrete,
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
        .Select(x => new Endpoint(x.Type, Loaded(x.Load!.ReturnType), Takers(x.Type)))
        .ToList();

    /// <summary>
    /// What a loader supplies: the elements of the tuple it returns, or the one value it returns (<c>CreateSharedRoom</c>'s
    /// caller), less the <see cref="IResult"/> that only decides whether the chain goes on. A nullable reference element
    /// (<c>Room?</c>) is the same runtime type as the parameter that takes it.
    /// </summary>
    private static IReadOnlyList<Type> Loaded(Type returned)
    {
        var value = returned.IsGenericType && (returned.GetGenericTypeDefinition() == typeof(Task<>) || returned.GetGenericTypeDefinition() == typeof(ValueTask<>))
            ? returned.GetGenericArguments()[0]
            : returned;
        return Elements(value).Where(e => e != typeof(IResult)).ToList();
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

    private static Endpoint Named(Type type) =>
        Endpoints.SingleOrDefault(e => e.Type == type).ShouldNotBeNull($"{type.Name} has a LoadAsync but the rule did not find it");

    [Fact]
    public void every_value_a_loader_supplies_is_taken_with_not_body()
    {
        Endpoints.ShouldNotBeEmpty("no endpoint with a LoadAsync found; the rule would pass vacuously");

        // Known positive: rename's loader supplies the room and the caller, and its PUT takes both.
        var rename = Named(typeof(RenameRoomEndpoint));
        rename.Loaded.ShouldBe([typeof(Room), typeof(Person)], ignoreOrder: true);
        rename.Taken().Select(t => t.ToString()).ShouldBe(["RenameRoomEndpoint.Put(Room room)", "RenameRoomEndpoint.Put(Person caller)"], ignoreOrder: true);

        // A Validate is checked too, and a loader's third and fourth values (a record of later reads) are as well.
        Named(typeof(SetRoomPeopleEndpoint)).Taken().Select(t => t.ToString())
            .ShouldContain("SetRoomPeopleEndpoint.Validate(OrgPeople org)");

        // Known exemption: the body. SetRoomPeople's Validate and PUT take the request's RoomPeople, which the loader also reads but
        // does not supply; it must stay bindable from the body, so the rule asks nothing of it.
        var people = Named(typeof(SetRoomPeopleEndpoint));
        people.Takers.Select(m => m.Name).ShouldBe(["Validate", "Put"], ignoreOrder: true);
        people.Loaded.ShouldNotContain(typeof(RoomPeople));
        people.Taken().ShouldNotContain(t => t.Parameter.ParameterType == typeof(RoomPeople));

        // The IResult decides whether the chain goes on; it is never taken again.
        Endpoints.ShouldAllBe(e => !e.Loaded.Contains(typeof(IResult)));

        Endpoints.SelectMany(e => e.Taken()).Where(t => !t.Marked).Select(t => t.ToString()).ToList().ShouldBeEmpty(
            "A value LoadAsync supplies must be taken with [NotBody], or a non-GET chain without a body type reads it from the request:\n");
    }
}
