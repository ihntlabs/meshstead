using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// The contract the idiom cleanup left (plan 2026-11-16-idiom-cleanup-2, Task 1.4; skill wolverine-http-return-types): an endpoint, and
/// every <c>Validate*</c>, <c>Before*</c> or <c>Load*</c> Wolverine runs before one, answers with a resource, a <see cref="ProblemDetails"/>,
/// a constant status or a Wolverine response type, never an <see cref="IResult"/>, except in the files that say why at the code
/// (<c>// Idiom deviation:</c>): a stream or file, raw content that is not a resource, or a verdict only the write itself can reach. And
/// the caller is the caller middleware's: no endpoint takes the principal, except the middleware and the anonymous routes (which have
/// no caller to load).
/// <para>
/// What is read: every type of Meshstead.Web (compiler-generated ones aside), for the <see cref="IResult"/> rule; the types with a
/// <c>[Wolverine*]</c> HTTP method, for the principal rule. <c>ChatHub</c> is SignalR, not Wolverine: it has no <c>[Wolverine*]</c>
/// method and no method by those names, so neither rule reads it (it reads the caller from its own <c>Context.User</c>).
/// </para>
/// </summary>
public class ReturnTypeTests
{
    /// <summary>
    /// The methods that answer with an <see cref="IResult"/>, each in a file with its <c>// Idiom deviation:</c> comment, by endpoint type and
    /// method name. Exact both ways and per method: a new <see cref="IResult"/> outside this list fails, a second one in a listed type too
    /// (review 1, I2: an unmarked <c>ValidateQuota</c> on a listed type survived a list keyed by type), and so does a listed method that no
    /// longer returns one, so the list only shrinks. Built from <c>git grep -l "Idiom deviation" -- src/Meshstead.Web</c>, less the files whose deviation is
    /// about something else (AdminRevokeStandingApproval, ReissueInvite, the three skill acts, Program.cs) and the two helpers whose
    /// IResult the listed Grant/Deny and Undo/Redo endpoints hand back (ApprovalDecisions, CheckpointView: no endpoint or before-method).
    /// </summary>
    private static readonly (string File, Type Endpoint, string Method)[] Allowed =
    [
        // Task 2.4 converts these two: a hand load with an empty 404.
        ("Admin/AgentPlatformPrompt.cs", typeof(AgentPlatformPromptEndpoint), nameof(AgentPlatformPromptEndpoint.Get)),
        ("Admin/UpdateAgent.cs", typeof(UpdateAgentEndpoint), nameof(UpdateAgentEndpoint.Put)),
        // Raw WebAuthn JSON from Identity; the registration's titled 500s, which only Identity's writes reach.
        ("Auth/PasskeyRegister.cs", typeof(PasskeyRegisterEndpoint), nameof(PasskeyRegisterEndpoint.Post)),
        ("Auth/PasskeyRegisterOptions.cs", typeof(PasskeyRegisterOptionsEndpoint), nameof(PasskeyRegisterOptionsEndpoint.Post)),
        ("Auth/PasskeySignInOptions.cs", typeof(PasskeySignInOptionsEndpoint), nameof(PasskeySignInOptionsEndpoint.Post)),
        // A verdict decided inside the locked write (owner's default 2).
        ("Chat/DenyApproval.cs", typeof(DenyApprovalEndpoint), nameof(DenyApprovalEndpoint.Post)),
        ("Chat/GrantApproval.cs", typeof(GrantApprovalEndpoint), nameof(GrantApprovalEndpoint.Post)),
        ("Chat/PostMessage.cs", typeof(PostMessageEndpoint), nameof(PostMessageEndpoint.Post)),
        ("Chat/RedoCheckpoint.cs", typeof(RedoCheckpointEndpoint), nameof(RedoCheckpointEndpoint.Post)),
        ("Chat/SendAway.cs", typeof(SendAwayEndpoint), nameof(SendAwayEndpoint.Post)),
        ("Chat/UndoCheckpoint.cs", typeof(UndoCheckpointEndpoint), nameof(UndoCheckpointEndpoint.Post)),
        ("Lifecycle/DeleteRoomEndpoint.cs", typeof(DeleteRoomEndpoint), nameof(DeleteRoomEndpoint.Delete)),
        ("Lifecycle/DeleteThreadEndpoint.cs", typeof(DeleteThreadEndpoint), nameof(DeleteThreadEndpoint.Delete)),
        // A file or a stream.
        ("Chat/FetchArtifact.cs", typeof(FetchArtifactEndpoint), nameof(FetchArtifactEndpoint.Get)),
        ("Lifecycle/DownloadRoom.cs", typeof(DownloadRoomEndpoint), nameof(DownloadRoomEndpoint.Get)),
        ("Lifecycle/DownloadThread.cs", typeof(DownloadThreadEndpoint), nameof(DownloadThreadEndpoint.Get)),
    ];

    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly IReadOnlyList<Type> WebTypes = typeof(Program).Assembly.GetTypes()
        .Where(t => t.GetCustomAttribute<CompilerGeneratedAttribute>() is null).ToList();

    private static bool IsEndpoint(MethodInfo m) => m.GetCustomAttributes<WolverineHttpMethodAttribute>().Any();

    /// <summary>A method Wolverine runs before an endpoint, by its name or its mark.</summary>
    private static bool IsBefore(MethodInfo m) =>
        m.Name.StartsWith("Validate", StringComparison.Ordinal) || m.Name.StartsWith("Before", StringComparison.Ordinal)
        || m.Name.StartsWith("Load", StringComparison.Ordinal) || m.GetCustomAttribute<WolverineBeforeAttribute>() is not null;

    private static Type Unwrapped(Type t) =>
        t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Task<>) || t.GetGenericTypeDefinition() == typeof(ValueTask<>))
            ? t.GetGenericArguments()[0]
            : t;

    // A ValueTuple of more than seven carries the rest in its eighth argument.
    private static IEnumerable<Type> Elements(Type t) =>
        t.IsValueType && typeof(ITuple).IsAssignableFrom(t) ? t.GetGenericArguments().SelectMany((e, i) => i == 7 ? Elements(e) : [e]) : [t];

    /// <summary>The endpoint and before-methods of <paramref name="types"/> that return an <see cref="IResult"/> (any type that is one), alone or in a tuple: the type and the method's name.</summary>
    private static List<(Type Type, string Method)> ReturningIResult(IEnumerable<Type> types) => types
        .SelectMany(t => t.GetMethods(Declared)
            .Where(m => IsEndpoint(m) || IsBefore(m))
            .Where(m => Elements(Unwrapped(m.ReturnType)).Any(e => typeof(IResult).IsAssignableFrom(e)))
            .Select(m => (t, m.Name)))
        .ToList();

    private static string Named((Type Type, string Method) m) => $"{m.Type.Name}.{m.Method}";

    /// <summary>The shapes the rule must catch, and the ones it must pass. Not in the app: the rule reads it as a type.</summary>
    public static class IResultFixture
    {
        public static IResult Validate() => throw new NotSupportedException();
        public static Task<(IResult, int)> LoadAsync() => throw new NotSupportedException();
        [WolverineBefore] public static NotFound Gate() => throw new NotSupportedException();
        [WolverineGet("/fixture/content")] public static Task<ContentHttpResult> Get() => throw new NotSupportedException();
        public static ValueTask<(ProblemDetails, string?)> BeforeAsync() => throw new NotSupportedException();
        [WolverinePost("/fixture/fine")] public static (int, Wolverine.OutgoingMessages) Post() => throw new NotSupportedException();
        public static IResult Helper() => throw new NotSupportedException();
    }

    [Fact]
    public void no_endpoint_or_before_method_returns_an_iresult_outside_the_files_that_say_why()
    {
        // Control: a bare IResult, one in a tuple in a Task, a concrete result type and a TypedResults type are caught; a ProblemDetails
        // tuple, an int with messages and a helper that Wolverine does not run are not.
        ReturningIResult([typeof(IResultFixture)]).Select(Named).ShouldBe(
            ["IResultFixture.Validate", "IResultFixture.LoadAsync", "IResultFixture.Gate", "IResultFixture.Get"], ignoreOrder: true);
        ReturningIResult(WebTypes).Select(Named).ShouldContain("DownloadRoomEndpoint.Get", "control: the app's IResult endpoints are found");
        Allowed.Select(a => (a.Endpoint, a.Method)).Distinct().Count().ShouldBe(Allowed.Length, "control: each method is listed once");

        var found = ReturningIResult(WebTypes);
        found.Where(r => !Allowed.Any(a => a.Endpoint == r.Type && a.Method == r.Method)).Select(Named).ToList()
            .ShouldBeEmpty("these return IResult outside the allow list; return a resource, a ProblemDetails from Validate/Load, [EmptyResponse], "
                + "an int or CreationResponse/AcceptResponse (skill wolverine-http-return-types), or say why at the code and list the file:\n");
        Allowed.Where(a => !found.Any(r => r.Type == a.Endpoint && r.Method == a.Method)).Select(a => $"{a.File}: {a.Endpoint.Name}.{a.Method}").ToList()
            .ShouldBeEmpty("these listed methods no longer return IResult; take them off the list:\n");
    }

    [Fact]
    public void every_listed_file_says_why_at_the_code()
    {
        var web = Path.Combine(RepoRoot(), "src", "Meshstead.Web");
        foreach (var (file, endpoint, _) in Allowed.DistinctBy(a => a.File))
        {
            var path = Path.Combine(web, file);
            File.Exists(path).ShouldBeTrue(file);
            var source = File.ReadAllText(path);
            source.ShouldContain($"class {endpoint.Name}", Case.Sensitive, $"{file} declares {endpoint.Name}");
            source.ShouldContain("// Idiom deviation:", Case.Sensitive, $"{file} returns IResult and must say why");
        }
    }

    /// <summary>The shapes the principal rule must catch and pass.</summary>
    public static class PrincipalFixture
    {
        public static ProblemDetails LoadAsync(ClaimsPrincipal user) => WolverineContinue.NoProblems;
        [WolverineGet("/fixture/principal")] public static string Get(ClaimsPrincipal user) => "";
    }

    [AllowAnonymous]
    public static class AnonymousPrincipalFixture
    {
        public static ProblemDetails Validate(ClaimsPrincipal user) => WolverineContinue.NoProblems;
        [WolverinePost("/fixture/anonymous-principal")] public static void Post(ClaimsPrincipal user) { }
    }

    public static class AnonymousMethodPrincipalFixture
    {
        [AllowAnonymous, WolverinePost("/fixture/anonymous-method-principal")] public static void Post(ClaimsPrincipal user) { }
    }

    /// <summary>
    /// The endpoint and before-methods of the HTTP endpoint types in <paramref name="types"/> that take a <see cref="ClaimsPrincipal"/>, as
    /// "Type.Method", less those of an anonymous route (<c>[AllowAnonymous]</c> on its class, or on every endpoint method of it).
    /// </summary>
    private static List<string> TakingThePrincipal(IEnumerable<Type> types) => types
        .Where(t => t.GetMethods(Declared).Any(IsEndpoint))
        .Where(t => !(t.GetCustomAttribute<AllowAnonymousAttribute>() is not null
                      || t.GetMethods(Declared).Where(IsEndpoint).All(m => m.GetCustomAttribute<AllowAnonymousAttribute>() is not null)))
        .SelectMany(t => t.GetMethods(Declared)
            .Where(m => IsEndpoint(m) || IsBefore(m))
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(ClaimsPrincipal)))
            .Select(m => $"{t.Name}.{m.Name}"))
        .ToList();

    [Fact]
    public void no_endpoint_takes_the_principal_but_the_anonymous_routes()
    {
        // Control: a signed-in endpoint's loader and method are caught; an anonymous class and an anonymous method are not.
        TakingThePrincipal([typeof(PrincipalFixture), typeof(AnonymousPrincipalFixture), typeof(AnonymousMethodPrincipalFixture)])
            .ShouldBe(["PrincipalFixture.LoadAsync", "PrincipalFixture.Get"], ignoreOrder: true);
        WebTypes.Where(t => t.GetMethods(Declared).Any(IsEndpoint)).ShouldContain(typeof(MeEndpoint), "control: the HTTP endpoint types are found");
        // The middleware takes it, and has no endpoint method: it is not one of the types read.
        typeof(CallerMiddleware).GetMethod(nameof(CallerMiddleware.LoadAsync))!.GetParameters().ShouldContain(p => p.ParameterType == typeof(ClaimsPrincipal));

        TakingThePrincipal(WebTypes).ShouldBeEmpty(
            "these endpoints read the principal; take the caller middleware's [NotBody] Person caller instead:\n");
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
