using System.Reflection;
using System.Runtime.CompilerServices;
using Alba;
using JasperFx.CodeGeneration;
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
using Npgsql;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Middleware;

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

    /// <summary>The rollout's shape, which Task 1.4 removed with <c>RoomAccess.ManagedAsync(user)</c>: the loader reads the caller itself and hands it on.</summary>
    public class SuppliesItsOwnCallerInATuple
    {
        public static Task<(IResult, Room?, Person)> LoadAsync() => throw new NotSupportedException();
        [WolverinePost("/fixture/own-tuple")] public void Post([NotBody] Person caller) { }
    }

    /// <summary>The shape CreateSharedRoom had until Task 1.3: the loader returns the caller alone.</summary>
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

    /// <summary>A before-method under any name, marked as one (skill wolverine-handlers-middleware, "MiddlewareScoping"): Wolverine runs it.</summary>
    public class TakesTheCallerInAWolverineBefore
    {
        [WolverineBefore] public static string Gate([NotBody] Person caller) => caller.DisplayName;
        [WolverinePost("/fixture/wolverine-before")] public void Post() { }
    }

    public class SuppliesItsOwnCallerFromAWolverineBefore
    {
        [WolverineBefore] public static Person Who() => throw new NotSupportedException();
        [WolverinePost("/fixture/own-wolverine-before")] public void Post([NotBody] Person caller) { }
    }

    /// <summary>Methods Wolverine does not run before an HTTP endpoint, though they carry a before-method's name or mark.</summary>
    public class TakesTheCallerOnlyWhereWolverineDoesNotRunIt
    {
        [WolverineIgnore] public static ProblemDetails LoadAsync(Person caller) => WolverineContinue.NoProblems;
        [WolverineBefore(MiddlewareScoping.MessageHandlers)] public static void BeforeMessaging(Person caller) { }
        [WolverinePost("/fixture/not-run")] public void Post() { }
    }

    private static HttpChain Chain<T>(System.Linq.Expressions.Expression<Action<T>> method) => HttpChain.ChainFor(method);

    [Fact]
    public void it_applies_to_a_signed_in_chain_that_takes_the_caller_and_loads_none_itself()
    {
        CallerMiddleware.AppliesTo(Chain<TakesTheCallerInItsMethod>(x => x.Post(null!))).ShouldBeTrue("the method takes the caller");
        CallerMiddleware.AppliesTo(Chain<TakesTheCallerInItsLoader>(x => x.Post())).ShouldBeTrue("its LoadAsync takes the caller");
        CallerMiddleware.AppliesTo(Chain<TakesTheCallerInItsValidate>(x => x.Get())).ShouldBeTrue("its Validate takes the caller");
        CallerMiddleware.AppliesTo(Chain<TakesTheCallerInAWolverineBefore>(x => x.Post())).ShouldBeTrue("a [WolverineBefore] method takes the caller");
    }

    [Fact]
    public void it_reads_the_before_methods_wolverine_runs_and_no_others()
    {
        // [WolverineIgnore] and a before-method scoped to message handlers are not run before an HTTP endpoint: their Person
        // is nobody's to supply, so they must not pull the read in.
        var chain = Chain<TakesTheCallerOnlyWhereWolverineDoesNotRunIt>(x => x.Post());
        chain.Middleware.OfType<MethodCall>().ShouldBeEmpty("control: Wolverine wove none of them into the chain");
        CallerMiddleware.TakesTheCaller(chain).ShouldBeFalse();
        CallerMiddleware.AppliesTo(chain).ShouldBeFalse();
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

    /// <summary>
    /// Every method of <paramref name="types"/> Wolverine would run before an endpoint by its name (<c>Before*</c>, <c>Load*</c>,
    /// <c>Validate*</c>) or its mark (<see cref="WolverineBeforeAttribute"/>) that returns a <see cref="Person"/>: bare, in a
    /// <see cref="Task{T}"/>/<see cref="ValueTask{T}"/>, or as an element of a tuple (an eighth element carries the rest), as "Type.Method".
    /// </summary>
    public static IEnumerable<string> PersonsSupplied(IEnumerable<Type> types) => types
        .Where(t => t.GetCustomAttribute<CompilerGeneratedAttribute>() is null)
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.Name.StartsWith("Before", StringComparison.Ordinal) || m.Name.StartsWith("Load", StringComparison.Ordinal)
                || m.Name.StartsWith("Validate", StringComparison.Ordinal) || m.GetCustomAttribute<WolverineBeforeAttribute>() is not null)
            .Where(m => Elements(Unwrapped(m.ReturnType)).Contains(typeof(Person)))
            .Select(m => $"{t.Name}.{m.Name}"));

    private static Type Unwrapped(Type t) =>
        t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Task<>) || t.GetGenericTypeDefinition() == typeof(ValueTask<>))
            ? t.GetGenericArguments()[0]
            : t;

    private static IEnumerable<Type> Elements(Type t) =>
        t.IsValueType && typeof(ITuple).IsAssignableFrom(t) ? t.GetGenericArguments().SelectMany((e, i) => i == 7 ? Elements(e) : [e]) : [t];

    /// <summary>
    /// The caller is the caller middleware's alone: no before-method in Meshstead.Web supplies a <see cref="Person"/> of its own. One that
    /// did would sit in a chain beside the middleware's (the predicate no longer holds such chains back, as the rollout bridge did until
    /// Task 1.4): two values of one type are two locals of one name, and the chain would not compile (CS0128); or, in a chain the
    /// middleware is not on, it would be a caller read some other way. The middleware's own <c>LoadAsync</c> is the one reader.
    /// </summary>
    [Fact]
    public void no_before_method_supplies_a_person_of_its_own()
    {
        // Control: every shape a loader could hand a Person on in is reported, and a loader that only takes the caller is not.
        PersonsSupplied([typeof(SuppliesItsOwnCallerInATuple), typeof(SuppliesItsOwnCallerAlone), typeof(SuppliesItsOwnCallerSync),
                typeof(SuppliesItsOwnCallerInAValueTask), typeof(SuppliesItsOwnCallerInALongTuple), typeof(SuppliesItsOwnCallerFromValidate),
                typeof(SuppliesItsOwnCallerFromAWolverineBefore), typeof(TakesTheCallerInItsLoader), typeof(TakesTheCallerInItsValidate)])
            .ShouldBe([
                "SuppliesItsOwnCallerInATuple.LoadAsync", "SuppliesItsOwnCallerAlone.LoadAsync", "SuppliesItsOwnCallerSync.Load",
                "SuppliesItsOwnCallerInAValueTask.BeforeAsync", "SuppliesItsOwnCallerInALongTuple.Validate", "SuppliesItsOwnCallerFromValidate.Validate",
                "SuppliesItsOwnCallerFromAWolverineBefore.Who",
            ], ignoreOrder: true);
        PersonsSupplied([typeof(CallerMiddleware)]).ShouldBe(["CallerMiddleware.LoadAsync"], "control: the middleware's own read is seen");

        PersonsSupplied(typeof(Program).Assembly.GetTypes().Where(t => t != typeof(CallerMiddleware))).ToList()
            .ShouldBeEmpty("these hand on a Person of their own; take the caller middleware's [NotBody] Person caller instead:\n");
    }
}

/// <summary>
/// The caller middleware in the app's own graph: where it is woven, read against the endpoint metadata the authorization middleware
/// reads (<see cref="IAllowAnonymous"/>, as <see cref="EndpointAuthorizationTests"/> does), so the predicate's idea of "anonymous"
/// (the attribute on the method or the class) cannot drift from the routes that really are anonymous: a route made anonymous
/// by convention would carry the middleware, which throws for a caller who is not signed in. Then the other direction, which fails
/// silently: a chain that takes a <c>[NotBody] Person</c> nothing supplies compiles, starts and runs with a blank caller
/// (<c>new Meshstead.Orgs.Person()</c>, empty ids). Wolverine's own view of each chain (the calls it wove, not the predicate's
/// reflection) must hand every Person taken, no anonymous route may take one, and no generated chain may build one. And the
/// middleware itself: it reads the caller from the principal only, once, as the hand load it replaced always did.
/// </summary>
[Collection("meshstead")]
public class CallerMiddlewareTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// The chains the middleware is on: the files Task 1.3 converted (their hand <c>LoadCallerAsync</c> gave way to a
    /// <c>[NotBody] Person</c>), by folder. A route that starts taking the caller, or stops, is added or removed here by intent, never
    /// by copying what a failure printed.
    /// </summary>
    private static readonly string[] Converted =
    [
        // Task 1.3, Lifecycle (every endpoint file in Meshstead.Web/Lifecycle): the files' routes by intent.
        "DELETE /api/rooms/{roomId}",                // DeleteRoomEndpoint
        "DELETE /api/threads/{threadId}",            // DeleteThreadEndpoint
        "DELETE /api/threads/{threadId}/hidden",     // UnhideThreadEndpoint
        "GET /api/admin/rooms/{roomId}/threads",     // AdminRoomThreadsEndpoint
        "GET /api/admin/thread-deletions",           // AdminThreadDeletionsEndpoint
        "GET /api/rooms/{roomId}/download",          // DownloadRoomEndpoint
        "GET /api/rooms/{roomId}/loss",              // RoomLossEndpoint
        "GET /api/rooms/{roomId}/notices",           // ListRoomNoticesEndpoint
        "GET /api/threads/{threadId}/download",      // DownloadThreadEndpoint
        "GET /api/threads/{threadId}/loss",          // ThreadLossEndpoint
        "POST /api/rooms/{roomId}/archive",          // ArchiveRoomEndpoint
        "POST /api/rooms/{roomId}/leave",            // LeaveRoomEndpoint
        "POST /api/rooms/{roomId}/restore",          // RestoreRoomEndpoint
        "PUT /api/rooms/{roomId}/agents",            // SetRoomAgentsEndpoint
        "PUT /api/rooms/{roomId}/name",              // RenameRoomEndpoint
        "PUT /api/rooms/{roomId}/owner",             // TransferRoomEndpoint
        "PUT /api/threads/{threadId}/hidden",        // HideThreadEndpoint

        // Task 1.3, Chat (every endpoint file in Meshstead.Web/Chat; ChatHub is SignalR, not a Wolverine route): the files' routes by intent.
        "DELETE /api/me/standing-approvals/{ruleId}",                       // RevokeStandingApprovalEndpoint
        "GET /api/me/standing-approvals",                                   // ListStandingApprovalsEndpoint
        "GET /api/rooms",                                                   // ListRoomsEndpoint
        "GET /api/rooms/{roomId}/threads",                                  // ListThreadsEndpoint
        "GET /api/threads/{threadId}/approvals",                            // ListApprovalsEndpoint
        "GET /api/threads/{threadId}/artifacts/{id}",                       // FetchArtifactEndpoint
        "GET /api/threads/{threadId}/checkpoints",                          // ListCheckpointsEndpoint
        "GET /api/threads/{threadId}/files",                                // ListFilesEndpoint
        "GET /api/threads/{threadId}/messages",                             // ReadMessagesEndpoint
        "GET /api/threads/{threadId}/turns/running",                        // ListRunningTurnsEndpoint
        // Workspace panel (what a chat's turns touched and its files; written with the middleware from the start): the files'
        // routes by intent.
        "GET /api/threads/{threadId}/workspaces",                          // ListThreadWorkspacesEndpoint
        "GET /api/threads/{threadId}/workspaces/{reference}/file",         // ReadWorkspaceFileEndpoint
        "GET /api/threads/{threadId}/workspaces/{reference}/files",        // ListWorkspaceFilesEndpoint
        "POST /api/agents/{agentId}/private-room",                          // PrivateRoomEndpoint
        "POST /api/rooms/{roomId}/threads",                                 // StartThreadEndpoint
        "POST /api/threads/{threadId}/agents/{agentId}/send-away",          // SendAwayEndpoint
        "POST /api/threads/{threadId}/approvals/{turnId}/{callId}/deny",    // DenyApprovalEndpoint
        "POST /api/threads/{threadId}/approvals/{turnId}/{callId}/grant",   // GrantApprovalEndpoint
        "POST /api/threads/{threadId}/checkpoints/{turnId}/redo",           // RedoCheckpointEndpoint
        "POST /api/threads/{threadId}/checkpoints/{turnId}/undo",           // UndoCheckpointEndpoint
        "POST /api/threads/{threadId}/messages",                            // PostMessageEndpoint

        // Task 1.3, Skills (every endpoint file in Meshstead.Web/Skills; SkillActAnswers and SkillChangeOp are helpers, not routes): the
        // files' routes by intent.
        "DELETE /api/skills/{skillId}",              // DeleteSkillEndpoint
        "POST /api/skill-changes/{changeId}/undo",   // UndoSkillChangeEndpoint
        "POST /api/skills/{skillId}/share",          // ShareSkillEndpoint
        // Skills Task 8 (what people read; written with the middleware from the start): the files' routes by intent.
        "GET /api/agents/{agentId}/skills",              // ListSkillsEndpoint
        "GET /api/agents/{agentId}/skills/changes",      // ListSkillChangesEndpoint
        "GET /api/skills/unread",                        // SkillsUnreadEndpoint
        "GET /api/skills/{skillId}",                     // GetSkillEndpoint
        "GET /api/skills/{skillId}/versions/{number}",   // GetSkillVersionEndpoint
        "GET /api/threads/{threadId}/skill-changes",     // ListThreadSkillChangesEndpoint

        // Network activity (what people read of their commands' connections; written with the middleware from the start): the file's route by intent.
        "GET /api/network-activity",                     // ListNetworkActivityEndpoint

        // Task 1.3, Admin (every endpoint file in Meshstead.Web/Admin that takes a caller): the files' routes by intent. The six that
        // read no caller (the provider list, provider settings, a provider's models and its delete, the usage and the
        // soul templates) take none, so the middleware is on none of them. AgentPlatformPrompt and ReissueInvite get only the
        // caller here (their loads are Task 2.4); UpdateAgent's loader takes it (agent-machine plan, Task 4).
        "DELETE /api/admin/network/{destinationId}",       // RemoveNetworkDestinationEndpoint
        "DELETE /api/admin/standing-approvals/{handle}",   // AdminRevokeStandingApprovalEndpoint
        "GET /api/admin/jobs",                             // AdminJobsEndpoint
        "GET /api/admin/network",                          // ListNetworkEndpoint
        "GET /api/admin/org-audit",                        // AdminOrgAuditEndpoint
        "GET /api/admin/room-audit",                       // AdminRoomAuditEndpoint
        "GET /api/admin/rooms",                            // AdminRoomsEndpoint
        "GET /api/admin/sandbox",                          // AdminSandboxEndpoint (the org's workspace network, E1-8)
        "GET /api/admin/standing-approvals",               // AdminStandingApprovalsEndpoint
        "GET /api/agents",                                 // ListAgentsEndpoint
        "GET /api/agents/{id}/platform-prompt",            // AgentPlatformPromptEndpoint
        "GET /api/people",                                 // ListPeopleEndpoint
        "POST /api/admin/jobs/{jobId}/pause",              // AdminPauseJobEndpoint
        "POST /api/agents",                                // CreateAgentEndpoint
        "POST /api/people",                                // CreatePersonEndpoint
        "POST /api/people/{id}/invite",                    // ReissueInviteEndpoint
        "POST /api/rooms",                                 // CreateSharedRoomEndpoint
        "PUT /api/admin/providers/{name}",                 // PutProviderEndpoint
        "PUT /api/agents/{id}",                            // UpdateAgentEndpoint
        "PUT /api/org/tag-rules",                          // PutTagRulesEndpoint
        "PUT /api/rooms/{roomId}/people",                  // SetRoomPeopleEndpoint

        // Scheduling S1 Task 7 (a person's Jobs page and the admin's switch; written with the middleware from the start): the files' routes by
        // intent. The five job routes take the caller for the owner gate; the switch (PutJobsPausedEndpoint) takes it in its loader.
        "DELETE /api/jobs/{jobId}",                        // DeleteJobEndpoint
        "GET /api/jobs",                                   // ListJobsEndpoint
        "POST /api/jobs/{jobId}/pause",                    // PauseJobEndpoint
        "POST /api/jobs/{jobId}/resume",                   // ResumeJobEndpoint
        "POST /api/jobs/{jobId}/run",                      // RunJobNowEndpoint
        "PUT /api/admin/jobs-paused",                      // PutJobsPausedEndpoint

        // Web search Task 2 (the org's search setting; written with the middleware from the start): both routes take the caller in their
        // loader, which loads the caller's org's setting.
        "GET /api/admin/search",                           // AdminSearchEndpoint
        "PUT /api/admin/search",                           // PutSearchEndpoint

        // Workspace network (E1-8, the org's switch; written with the middleware from the start): the switch takes the caller in its loader.
        "PUT /api/admin/workspace-network",                // PutWorkspaceNetworkEndpoint

        // Web search Task 5 (the tool list's note about search): the list's loader takes the caller to load the caller's org's setting.
        "GET /api/admin/tools",                            // AdminToolsEndpoint

        // Task 1.3, Auth/Setup (every endpoint file in Meshstead.Web/Auth and Meshstead.Web/Setup): the files' routes by intent. Only
        // GET /api/me is signed in. The other seven are [AllowAnonymous] (sign-out, the two passkey sign-in and two registration routes,
        // the setup and its status): nobody is signed in to load, so they take no caller and the middleware is on none of them.
        "GET /api/me",                                     // MeEndpoint

        // Credential-brokered Git Task 2 (the caller's Git connections; written with the middleware from the start): the list's
        // loader takes the caller, the connect's method takes it, and the remove's loader takes it.
        "DELETE /api/me/git/connections/{id}",   // DeleteGitConnectionEndpoint
        "GET /api/me/git/connections",           // ListGitConnectionsEndpoint
        "PUT /api/me/git/connections/{kind}",    // PutGitConnectionEndpoint
    ];

    private sealed record Mapped(HttpChain Chain, bool AnonymousByMetadata)
    {
        public string Name => $"{string.Join(",", Chain.HttpMethods)} {Chain.RoutePattern!.RawText}";
        public bool HasCaller => Chain.Middleware.OfType<MethodCall>().Any(m => m.HandlerType == typeof(CallerMiddleware));
    }

    /// <summary>The calls Wolverine wove into <paramref name="chain"/> before its method (its class's before-methods as Wolverine found them, and any middleware).</summary>
    private static IEnumerable<MethodCall> WovenBefore(HttpChain chain) => chain.Middleware.OfType<MethodCall>();

    /// <summary>A woven call or the method itself has a <see cref="Person"/> parameter.</summary>
    private static bool TakesAPerson(HttpChain chain) =>
        WovenBefore(chain).Append(chain.Method).Any(m => m.Method.GetParameters().Any(p => p.ParameterType == typeof(Person)));

    /// <summary>A woven call creates a <see cref="Person"/> (the caller middleware's, or a hand loader's, a tuple element included).</summary>
    private static bool SuppliesAPerson(HttpChain chain) =>
        WovenBefore(chain).Any(m => m.Creates.Any(v => v.VariableType == typeof(Person)));

    private static IEnumerable<string> AnonymousTakingAPerson(IEnumerable<Mapped> chains) =>
        chains.Where(c => c.AnonymousByMetadata && TakesAPerson(c.Chain)).Select(c => c.Name);

    private static IEnumerable<string> TakingAPersonNobodySupplies(IEnumerable<Mapped> chains) =>
        chains.Where(c => TakesAPerson(c.Chain) && !SuppliesAPerson(c.Chain)).Select(c => c.Name);

    private static HttpChain Fixture<T>(System.Linq.Expressions.Expression<Action<T>> method) => HttpChain.ChainFor(method);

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
    public void no_route_the_metadata_calls_anonymous_takes_a_person()
    {
        // Control: the check reports a chain mapped as anonymous that takes a Person, and passes one that takes none.
        AnonymousTakingAPerson([
                new(Fixture<CallerMiddlewarePredicateTests.AnonymousMethod>(x => x.Post(null!)), AnonymousByMetadata: true),
                new(Fixture<CallerMiddlewarePredicateTests.TakesNoCaller>(x => x.Post()), AnonymousByMetadata: true),
            ]).ShouldBe(["POST /fixture/anonymous"]);

        // Nobody is signed in on an anonymous route, so there is no caller to load: any Person it took would be built blank.
        AnonymousTakingAPerson(Chains()).ToList().ShouldBeEmpty("these anonymous routes take a Person, which can only be blank:\n");
    }

    [Fact]
    public void every_chain_that_takes_a_person_is_handed_one()
    {
        var chains = Chains();
        // ArchiveRoom, then CreateSharedRoom, was this control until Task 1.3 converted them; no route of the app loads its own caller
        // now, so the control is a fixture whose loader returns the Person its method takes, woven as Wolverine weaves the app's.
        var own = Fixture<LoadsItsOwnCaller>(x => x.Post(null!));
        TakesAPerson(own).ShouldBeTrue("control: the fixture's Post takes the Person its loader hands on");
        SuppliesAPerson(own).ShouldBeTrue("control: its LoadAsync's (ProblemDetails, Person) creates one");
        chains.Count(c => TakesAPerson(c.Chain)).ShouldBeGreaterThan(10, "control: the chains that take a caller are found");

        // Control: the check reports a Person taken in the method or in a [WolverineBefore] with nothing woven to create it, and
        // passes one whose loader creates it.
        TakingAPersonNobodySupplies([
                new(Fixture<CallerMiddlewarePredicateTests.TakesTheCallerInItsMethod>(x => x.Post(null!)), false),
                new(Fixture<CallerMiddlewarePredicateTests.TakesTheCallerInAWolverineBefore>(x => x.Post()), false),
                new(Fixture<CallerMiddlewarePredicateTests.SuppliesItsOwnCallerInATuple>(x => x.Post(null!)), false),
            ]).ShouldBe(["POST /fixture/method", "POST /fixture/wolverine-before"], ignoreOrder: true);

        TakingAPersonNobodySupplies(chains).ToList().ShouldBeEmpty(
            "these chains take a Person that neither the caller middleware nor their own loader supplies; Wolverine builds it blank (new Person(), empty ids):\n");
    }

    /// <summary>
    /// The generated source, read rather than reasoned about (skill wolverine-observability-command-line-diagnostics,
    /// "Targeted code generation preview"): what a Person nothing supplies turns into, through JasperFx's
    /// <see cref="DynamicCodeBuilder"/>, as <c>codegen preview</c> does. Not on the shared host: generating there skips the chains a
    /// request already compiled and leaves the others attached to an assembly that is never compiled, so a later first request
    /// answers 500 ("Failed to resolve the generated handler type"). So a private host, on a database of its own, which this test
    /// creates and drops: its Wolverine node and its startup services never touch the shared store.
    /// </summary>
    [Fact]
    public async Task no_generated_chain_builds_a_blank_person()
    {
        var database = "meshstead_codegen_" + Guid.NewGuid().ToString("N")[..12];
        var connectionString = new NpgsqlConnectionStringBuilder(f.ConnectionString) { Database = database }.ConnectionString;
        var dataDir = Directory.CreateTempSubdirectory("meshstead-codegen-").FullName;
        await AdminAsync($"CREATE DATABASE {database}");
        try
        {
            string app;
            await using (var host = await AlbaHost.For<Program>(x =>
            {
                x.UseSetting("ConnectionStrings:Meshstead", connectionString);
                x.UseSetting("Meshstead:DataDir", dataDir);
                x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
                x.ConfigureServices(services => services.DisableAllExternalWolverineTransports());
            }))
            {
                // The service source is what lets the generator resolve the host's own services (the outboxed session factory, say).
                app = new DynamicCodeBuilder(host.Services, host.Services.GetServices<ICodeFileCollection>().ToArray())
                {
                    ServiceVariableSource = new JasperFx.CodeGeneration.Services.ServiceCollectionServerVariableSource(host.Services.GetRequiredService<JasperFx.IServiceContainer>()),
                }.GenerateAllCode();
            }

            app.ShouldContain("class PUT_api_rooms_roomId_name", Case.Sensitive, "control: the HTTP chains were generated");
            app.ShouldContain("Meshstead.Web.Lifecycle.RenameRoomEndpoint.LoadAsync(", Case.Sensitive, "control: a chain's before-method calls are in it");
            BlankPerson.Matches(app).Select(m => m.Value).Distinct().ToList()
                .ShouldBeEmpty("a chain takes a Person nothing supplies, and builds it blank");
        }
        finally
        {
            // Only this database's pool: the shared host's are left alone. FORCE ends any session still open on it.
            using (var pooled = new NpgsqlConnection(connectionString)) NpgsqlConnection.ClearPool(pooled);
            await AdminAsync($"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
            Directory.Delete(dataDir, recursive: true);
        }
    }

    /// <summary>
    /// How generated code builds a Person nothing supplies. Wolverine 6.64.0 writes <c>var person = new Meshstead.Orgs.Person();</c>
    /// (seen in review 1's probe, and what the reviewer's r2/r11 rows turn this guard red on). The pattern also takes the forms
    /// another generator version might write (a bare type name, <c>global::</c>), so a formatting change does not leave the
    /// guard blind. A chain built outside the app's own graph cannot stand in as a control here: the generator refuses its
    /// unsupplied Person as unresolvable instead of building one.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex BlankPerson =
        new(@"new\s+(global::)?(Meshstead\.Orgs\.)?Person\s*\(\s*\)");

    [Fact]
    public void the_blank_person_pattern_matches_every_way_it_is_written_and_nothing_else()
    {
        foreach (var written in new[] { "var person = new Meshstead.Orgs.Person();", "var person = new Person();",
                     "var person = new global::Meshstead.Orgs.Person();", "new Meshstead.Orgs.Person ( )" })
            BlankPerson.IsMatch(written).ShouldBeTrue(written);
        foreach (var other in new[] { "var person = await Meshstead.Web.Auth.CallerMiddleware.LoadAsync(httpContext.User, documentSession, ct);",
                     "new Meshstead.Orgs.PersonCreated()", "new Meshstead.Orgs.Person(id)", "new Meshstead.Web.Admin.CreatePerson()" })
            BlankPerson.IsMatch(other).ShouldBeFalse(other);
    }

    private async Task AdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// A chain that loads its own caller: its loader returns the <see cref="Person"/> its method takes. ArchiveRoom, then
    /// CreateSharedRoom, had this shape until Task 1.3 converted them; it is a fixture now, with nothing of the app's, for the check
    /// below that every Person taken is supplied (no app route has the shape: <c>no_before_method_supplies_a_person_of_its_own</c>).
    /// </summary>
    public class LoadsItsOwnCaller
    {
        public static Task<(ProblemDetails, Person)> LoadAsync() => throw new NotSupportedException();
        [WolverinePost("/fixture/loads-its-own-caller")] public void Post([NotBody] Person caller) { }
    }

    [Fact]
    public void no_chain_carries_the_middleware_beside_a_loader_that_creates_a_person()
    {
        // With the rollout bridge gone, the predicate would weave the middleware into a chain whose loader hands on a Person too.
        CallerMiddleware.AppliesTo(Fixture<LoadsItsOwnCaller>(x => x.Post(null!))).ShouldBeTrue("control: the predicate no longer holds such a chain back");
        // So in the app: no woven chain carries both the middleware and a woven call of its own that creates a Person.
        Chains().Where(c => c.HasCaller && WovenBefore(c.Chain).Any(m => m.HandlerType != typeof(CallerMiddleware) && m.Creates.Any(v => v.VariableType == typeof(Person))))
            .Select(c => c.Name).ToList().ShouldBeEmpty("these chains would declare two Person locals:\n");
    }

    [Fact]
    public void the_middleware_reads_the_caller_from_the_principal_alone()
    {
        // Every parameter of a middleware method is bound as an endpoint's is: a Guid or a string would come from the route or
        // the query string, so a caller could name someone else. Only the principal (authenticated) says who is acting.
        string[] conventional = [.. MiddlewarePolicy.BeforeMethodNames, .. MiddlewarePolicy.AfterMethodNames, .. MiddlewarePolicy.AfterCommitMethodNames,
            .. MiddlewarePolicy.FinallyMethodNames, .. MiddlewarePolicy.OnExceptionMethodNames];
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
