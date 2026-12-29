using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ArchUnitNET.Domain;
using ArchUnitNET.Domain.Dependencies;
using JasperFx;
using Marten;
using Meshstead.Messages;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// Pure DB-less idiom guards for Wolverine 6 and Marten 9.
/// Every rule enforces zero temporary exceptions, retaining only explicit documented permanent exceptions.
/// </summary>
public class IdiomGuardTests
{
    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly System.Reflection.Assembly WebAssembly = typeof(Program).Assembly;
    private static readonly System.Reflection.Assembly MessagesAssembly = typeof(ExecuteTool).Assembly;

    // ---- 1. Zero manual SaveChangesAsync() when IDocumentSession is injected ----

    private static readonly HashSet<string> PermanentSaveChangesExceptions = new(StringComparer.Ordinal)
    {
        // 202/404 race-winner semantics: DeleteRoomEndpoint persists RoomDeletion before cascading PurgeRoom.
        "DeleteRoomEndpoint",
        // Identity/upload endpoints that commit before external/blob/auth side effects.
        "PasskeyRegisterEndpoint",
        "PasswordRegisterEndpoint",
        "UploadAttachmentEndpoint",
        "DeleteProviderEndpoint",
    };

    [Fact]
    public void no_injected_document_session_save_changes()
    {
        var callers = ArchitectureModel.Source.Types
            .Where(t => IsWolverineEndpointOrHandler(t))
            .Where(CallsSaveChangesOnInjectedSession)
            .Select(t => t.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var stale = PermanentSaveChangesExceptions
            .Where(e => !callers.Contains(e, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        stale.ShouldBeEmpty(
            "PermanentSaveChangesExceptions contains stale entries that no longer call SaveChangesAsync/SaveChanges on an injected IDocumentSession:\n");

        var unexpected = callers
            .Where(c => !PermanentSaveChangesExceptions.Contains(c))
            .ToList();
        unexpected.ShouldBeEmpty(
            "Wolverine endpoints/handlers taking IDocumentSession must rely on AutoApplyTransactions() instead of calling SaveChangesAsync() (directly or via helpers):\n");
    }

    private static bool IsWolverineEndpointOrHandler(IType type)
    {
        var clr = FindClrType(type);
        if (clr is null || (clr.IsAbstract && !clr.IsSealed) || clr.GetCustomAttribute<CompilerGeneratedAttribute>() is not null)
            return false;

        if (IsHttpEndpointType(clr))
            return true;

        return (clr.Name.EndsWith("Handler", StringComparison.Ordinal) || typeof(Saga).IsAssignableFrom(clr))
            && clr.Name != "ApiKeyAuthenticationHandler";
    }

    private static bool CallsSaveChangesOnInjectedSession(IType archType)
    {
        var clr = FindClrType(archType);
        if (clr is null)
            return false;

        // Seed BFS with methods on this type that inject IDocumentSession directly.
        var sessionMethods = clr.GetMethods(Declared)
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(IDocumentSession)))
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);

        if (sessionMethods.Count == 0)
            return false;

        var typesByFullName = ArchitectureModel.Source.Types
            .GroupBy(t => t.FullName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(IType Type, string MemberName)>();

        foreach (var member in archType.Members)
        {
            var memberName = member.Name.Split('(')[0];
            if (sessionMethods.Contains(memberName) && visited.Add($"{archType.FullName}::{member.Name}"))
                queue.Enqueue((archType, member.Name));
        }

        while (queue.Count > 0)
        {
            var (currentType, currentMemberFullName) = queue.Dequeue();
            var currentMember = currentType.Members.FirstOrDefault(m => m.Name == currentMemberFullName);
            if (currentMember is null)
                continue;

            foreach (var call in currentMember.Dependencies.OfType<MethodCallDependency>())
            {
                var target = call.TargetMember;
                var targetTypeFullName = target.DeclaringType?.FullName;
                if (targetTypeFullName is null)
                    continue;

                var targetShortName = target.Name.Split('(')[0];
                if (targetShortName is "SaveChangesAsync" or "SaveChanges"
                    && targetTypeFullName is "Marten.IDocumentSession" or "JasperFx.Core.IDocumentOperations")
                {
                    return true;
                }

                // Follow calls into helpers that receive IDocumentSession as a parameter (ignoring unrelated manual-session helpers).
                if (!targetTypeFullName.StartsWith("Meshstead", StringComparison.Ordinal))
                    continue;

                var takesSession = target.Name.Contains("Marten.IDocumentSession", StringComparison.Ordinal);
                var sameOrNestedType = targetTypeFullName == archType.FullName
                    || targetTypeFullName.StartsWith(archType.FullName + "+", StringComparison.Ordinal);
                if (!takesSession && !sameOrNestedType)
                    continue;

                if (!typesByFullName.TryGetValue(targetTypeFullName, out var targetArchType))
                    continue;

                // Match the specific target overload so calling a non-saving helper on a class with other saving methods doesn't false-positive.
                foreach (var nextMember in targetArchType.Members.Where(m => m.Name == target.Name))
                {
                    if (visited.Add($"{targetArchType.FullName}::{nextMember.Name}"))
                        queue.Enqueue((targetArchType, nextMember.Name));
                }
            }
        }

        return false;
    }

    // ---- 2. No [WolverineGet] depends directly or transitively on IDocumentSession (or persistence-loading attributes) without [NonTransactional] ----

    [Fact]
    public void wolverine_get_endpoints_do_not_depend_on_document_session()
    {
        var offenders = new List<string>();

        foreach (var type in WebAssembly.GetTypes().Where(IsHttpEndpointType))
        {
            if (type.GetCustomAttribute<NonTransactionalAttribute>() is not null)
                continue;

            var getMethods = type.GetMethods(Declared)
                .Where(m => m.GetCustomAttribute<WolverineGetAttribute>() is not null
                    && m.GetCustomAttribute<NonTransactionalAttribute>() is null)
                .ToList();

            if (getMethods.Count == 0)
                continue;

            var beforeMethods = type.GetMethods(Declared)
                .Where(m => m.Name is "LoadAsync" or "Load"
                    || m.Name.StartsWith("Validate", StringComparison.Ordinal)
                    || m.Name.StartsWith("Before", StringComparison.Ordinal)
                    || m.GetCustomAttribute<WolverineBeforeAttribute>() is not null)
                .ToList();

            foreach (var method in getMethods.Concat(beforeMethods))
            {
                foreach (var param in method.GetParameters())
                {
                    if (DependsOnAny(param.ParameterType, typeof(IDocumentSession)))
                        offenders.Add($"{type.Name}.{method.Name}({param.Name}: {param.ParameterType.Name})");

                    if (param.GetCustomAttributes(inherit: false).Any(a => LoadsADocument(a.GetType())))
                        offenders.Add($"{type.Name}.{method.Name}([{string.Join(",", param.GetCustomAttributes(inherit: false).Where(a => LoadsADocument(a.GetType())).Select(a => a.GetType().Name))}] {param.Name})");
                }
            }
        }

        var distinct = offenders.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        distinct.ShouldBeEmpty(
            "[WolverineGet] endpoints must use IQuerySession (or [NonTransactional]), never IDocumentSession directly/transitively or [Entity]/[Aggregate] without [NonTransactional]:\n");
    }

    private static readonly string[] PersistenceNamespaces = ["Wolverine.Persistence", "Wolverine.Marten", "Wolverine.Http.Marten"];

    private static bool LoadsADocument(Type attribute) =>
        attribute.Namespace is { } ns && PersistenceNamespaces.Any(p => ns == p || ns.StartsWith(p + ".", StringComparison.Ordinal));

    private static readonly Lazy<Type[]> ConcreteMeshsteadTypes = new(() =>
        ArchitectureModel.Assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsInterface && !t.IsAbstract && t.GetCustomAttribute<CompilerGeneratedAttribute>() is null)
            .ToArray());

    private static bool DependsOnAny(Type root, params Type[] targets)
    {
        var targetSet = targets.ToHashSet();
        var visited = new HashSet<Type>();
        var queue = new Queue<Type>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current))
                continue;

            if (targetSet.Contains(current))
                return true;

            if (current.Assembly.GetName().Name?.StartsWith("Meshstead", StringComparison.Ordinal) != true)
                continue;

            if (current.IsInterface || current.IsAbstract)
            {
                foreach (var impl in ConcreteMeshsteadTypes.Value)
                {
                    if (current.IsAssignableFrom(impl))
                        queue.Enqueue(impl);
                }
                continue;
            }

            foreach (var ctor in current.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                foreach (var param in ctor.GetParameters())
                    queue.Enqueue(param.ParameterType);
            }
        }

        return false;
    }

    // ---- 3. Every Marten Saga subclass uses optimistic concurrency ----

    [Fact]
    public void every_marten_saga_uses_optimistic_concurrency()
    {
        var programText = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Meshstead.Web", "Program.cs"));

        var sagas = ArchitectureModel.Assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(Saga).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        sagas.ShouldNotBeEmpty();

        var missingVersion = sagas.Where(t => t.GetProperty("Version") is null).Select(t => t.Name).ToList();
        missingVersion.ShouldBeEmpty("Every Marten Saga must inherit int Version for optimistic concurrency.");

        var misconfigured = sagas
            .Where(t => Regex.IsMatch(
                programText,
                $@"For<{Regex.Escape(t.Name)}>\(\)[^\;]*\.UseOptimisticConcurrency\(true\)",
                RegexOptions.Singleline))
            .Select(t => t.Name)
            .ToList();

        misconfigured.ShouldBeEmpty(
            "Wolverine.Saga subclasses inherit int Version for numeric-revision optimistic concurrency automatically; do not call .UseOptimisticConcurrency(true) on a Saga (it throws at runtime):\n");
    }

    // ---- 4. No raw Events.Append / Events.AppendOptimistic anywhere in src/ (source + IL check) ----

    [Fact]
    public void no_raw_events_append_on_conversation_thread()
    {
        var srcRoot = Path.Combine(RepoRoot(), "src");
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            if (Regex.IsMatch(text, @"\bEvents\.Append(?:Optimistic)?\s*\("))
            {
                var rel = Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/');
                offenders.Add(rel);
            }
        }

        var eventStoreTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            typeof(IDocumentSession).GetProperty("Events")!.PropertyType.FullName!,
            "JasperFx.Events.IEventOperations",
            "Marten.Events.IEventStoreOperations",
        };

        foreach (var archType in ArchitectureModel.Source.Types)
        {
            foreach (var member in archType.Members)
            {
                var hasAppendCall = member.Dependencies
                    .OfType<MethodCallDependency>()
                    .Any(call =>
                    {
                        var targetType = call.TargetMember.DeclaringType?.FullName;
                        var methodName = call.TargetMember.Name.Split('(')[0];
                        return targetType is not null
                            && eventStoreTypes.Contains(targetType)
                            && methodName is "Append" or "AppendOptimistic";
                    });
                if (hasAppendCall)
                    offenders.Add($"{archType.FullName}.{member.Name.Split('(')[0]}");
            }
        }

        offenders = offenders.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        offenders.ShouldBeEmpty(
            "ConversationThread writes must use FetchForExclusiveWriting<ConversationThread>, never raw Events.Append(...):\n");
    }

    // ---- 5. Multi-endpoint classes must consume class-level LoadAsync/Validate/Before outputs ----

    [Fact]
    public void multi_endpoint_classes_consume_class_level_before_outputs()
    {
        var offenders = new List<string>();

        foreach (var type in WebAssembly.GetTypes().Where(IsHttpEndpointType))
        {
            var httpMethods = type.GetMethods(Declared)
                .Where(m => m.GetCustomAttributes<WolverineHttpMethodAttribute>().Any())
                .ToList();

            if (httpMethods.Count < 2)
                continue;

            var beforeOutputs = type.GetMethods(Declared)
                .Where(m => m.Name is "LoadAsync" or "Load"
                    || m.Name.StartsWith("Validate", StringComparison.Ordinal)
                    || m.Name.StartsWith("Before", StringComparison.Ordinal)
                    || m.GetCustomAttribute<WolverineBeforeAttribute>() is not null)
                .SelectMany(m => UnwrapOutputTypes(m.ReturnType))
                .Distinct()
                .ToList();

            if (beforeOutputs.Count == 0)
                continue;

            foreach (var endpoint in httpMethods)
            {
                var paramTypes = endpoint.GetParameters().Select(p => p.ParameterType).ToHashSet();
                if (beforeOutputs.Any(o => !paramTypes.Contains(o)))
                {
                    offenders.Add(type.Name);
                    break;
                }
            }
        }

        offenders.Sort(StringComparer.Ordinal);
        offenders.ShouldBeEmpty(
            "Multi-endpoint classes with class-level LoadAsync/Validate/Before must consume its outputs in every endpoint method (or split into 1-endpoint classes):\n");
    }

    private static IEnumerable<Type> UnwrapOutputTypes(Type returnType)
    {
        var unwrapped = returnType.IsGenericType
            && (returnType.GetGenericTypeDefinition() == typeof(Task<>) || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            ? returnType.GetGenericArguments()[0]
            : returnType;

        if (unwrapped == typeof(void) || unwrapped == typeof(Task) || unwrapped == typeof(ValueTask))
            return [];

        var elements = unwrapped.IsValueType && typeof(ITuple).IsAssignableFrom(unwrapped)
            ? FlattenTuple(unwrapped)
            : [unwrapped];

        return elements.Where(t =>
            t != typeof(IResult)
            && t != typeof(ProblemDetails)
            && t != typeof(WolverineContinue));
    }

    private static IEnumerable<Type> FlattenTuple(Type tuple) =>
        tuple.GetGenericArguments().SelectMany((t, i) => i == 7 ? FlattenTuple(t) : [t]);

    // ---- 6. Every durable message carries [MessageIdentity] ----

    private static readonly HashSet<string> NonMessageWireDtos = new(StringComparer.Ordinal)
    {
        "TurnContextWire",
        "PartOutput",
    };

    [Fact]
    public void durable_messages_carry_message_identity()
    {
        var messageTypes = MessagesAssembly.GetTypes()
            .Where(t => t.IsPublic && (t.IsClass || t.IsValueType) && !t.IsEnum && !t.IsAbstract)
            .Where(t => !NonMessageWireDtos.Contains(t.Name))
            .Append(WebAssembly.GetType("Meshstead.Web.Channels.SlackSocketConfigChanged", throwOnError: true)!)
            .Append(WebAssembly.GetType("Meshstead.Web.Channels.DiscordGatewayConfigChanged", throwOnError: true)!)
            .Append(WebAssembly.GetType("Meshstead.Web.Channels.TelegramPollingConfigChanged", throwOnError: true)!)
            .ToList();

        var missing = messageTypes
            .Where(t => t.GetCustomAttribute<MessageIdentityAttribute>() is null)
            .Select(t => t.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        missing.ShouldBeEmpty(
            "Every durable message in Meshstead.Messages (and durable-routed messages) must carry [MessageIdentity(\"meshstead.*.v1\")]:\n");
    }

    // ---- 7. No Wolverine HTTP endpoint injects IMessageBus / IMessageContext directly or transitively ----

    private static readonly HashSet<string> PermanentMessageBusExceptions = new(StringComparer.Ordinal)
    {
        // Correlation-ID middleware only attaches X-Correlation-ID when IMessageBus is injected.
        "DeleteRoomEndpoint",
    };

    [Fact]
    public void http_endpoints_do_not_inject_message_bus()
    {
        var offenders = new List<string>();

        foreach (var type in WebAssembly.GetTypes().Where(IsHttpEndpointType))
        {
            var ctorDepends = !(type.IsAbstract && type.IsSealed)
                && type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Any(c => c.GetParameters().Any(p => DependsOnAny(p.ParameterType, typeof(IMessageBus), typeof(IMessageContext))));

            var methodDepends = type.GetMethods(Declared).Any(m =>
                (m.GetCustomAttributes<WolverineHttpMethodAttribute>().Any()
                    || m.Name is "LoadAsync" or "Load"
                    || m.Name.StartsWith("Validate", StringComparison.Ordinal)
                    || m.Name.StartsWith("Before", StringComparison.Ordinal)
                    || m.GetCustomAttribute<WolverineBeforeAttribute>() is not null)
                && m.GetParameters().Any(p => DependsOnAny(p.ParameterType, typeof(IMessageBus), typeof(IMessageContext))));

            if (ctorDepends || methodDepends)
                offenders.Add(type.Name);
        }

        offenders = offenders.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        var stale = PermanentMessageBusExceptions
            .Where(e => !offenders.Contains(e, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        stale.ShouldBeEmpty(
            "PermanentMessageBusExceptions contains stale entries that no longer depend on IMessageBus/IMessageContext:\n");

        var unexpected = offenders
            .Where(o => !PermanentMessageBusExceptions.Contains(o))
            .ToList();
        unexpected.ShouldBeEmpty(
            "Wolverine HTTP endpoints must return OutgoingMessages instead of injecting IMessageBus or IMessageContext (directly or transitively):\n");
    }

    // ---- 8. No IQuerySession-only handler returns OutgoingMessages without IDocumentSession or [Transactional] ----

    [Fact]
    public void query_session_handlers_do_not_claim_transactional_outbox()
    {
        var handlerAssemblies = new[]
        {
            WebAssembly,
            typeof(Meshstead.Agent.Boards.CardWorkflowSaga).Assembly,
            typeof(Meshstead.Tools.ListStore).Assembly,
            typeof(Meshstead.Rooms.MartenConversationReader).Assembly,
        };

        var offenders = new List<string>();

        foreach (var type in handlerAssemblies.SelectMany(a => a.GetTypes()))
        {
            if ((type.IsAbstract && !type.IsSealed) || !type.Name.EndsWith("Handler", StringComparison.Ordinal))
                continue;

            if (type.GetCustomAttribute<TransactionalAttribute>() is not null)
                continue;

            foreach (var method in type.GetMethods(Declared))
            {
                if (method.Name is not ("Handle" or "HandleAsync" or "Consume" or "ConsumeAsync"))
                    continue;

                if (method.GetCustomAttribute<TransactionalAttribute>() is not null)
                    continue;

                var paramTypes = method.GetParameters().Select(p => p.ParameterType).ToList();
                var takesQueryOnly = paramTypes.Contains(typeof(IQuerySession)) && !paramTypes.Contains(typeof(IDocumentSession));
                if (!takesQueryOnly)
                    continue;

                if (ReturnsOutgoingMessages(method.ReturnType))
                    offenders.Add(type.Name);
            }
        }

        offenders = offenders.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        offenders.ShouldBeEmpty(
            "Handlers returning OutgoingMessages with IQuerySession (no IDocumentSession or [Transactional]) bypass the Marten outbox transaction:\n");
    }

    private static bool ReturnsOutgoingMessages(Type returnType)
    {
        var unwrapped = returnType.IsGenericType
            && (returnType.GetGenericTypeDefinition() == typeof(Task<>) || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            ? returnType.GetGenericArguments()[0]
            : returnType;

        if (unwrapped == typeof(OutgoingMessages))
            return true;

        return unwrapped.IsValueType
            && typeof(ITuple).IsAssignableFrom(unwrapped)
            && FlattenTuple(unwrapped).Contains(typeof(OutgoingMessages));
    }

    // ---- 9. ThreadEraser covers every thread-keyed Marten document ----

    private static readonly HashSet<string> ThreadEraserAllowlist = new(StringComparer.Ordinal)
    {
        // Billing/usage history kept after a thread is erased so totals still add up.
        "ProviderCallRecord",
        "BackgroundProviderCallRecord",
        // Saved memories retain optional provenance ThreadId and survive thread deletion.
        "Memory",
        // Linked external messaging account holds a nullable ActiveThreadId pointer; deleting would unlink the user.
        "ChannelAccount",
        // View DTO projected from NetworkUse, not a Marten document.
        "NetworkActivityBlock",
        // In-memory short-lived preview proxy session, not persisted in Marten.
        "PreviewSession",
        // Input DTO passed to IToolOutputArchiver.EnsureArchivedBatchAsync (persisted as Artifact, which is covered).
        "ArchivedToolOutput",
    };

    private static readonly Type[] ThreadEraserHelpers =
    [
        typeof(Meshstead.Web.Lifecycle.ThreadEraser),
        typeof(Meshstead.Tools.CheckpointStore),
        typeof(Meshstead.Skills.SkillStore),
        typeof(Meshstead.Memories.LearnedStore),
        typeof(Meshstead.Vault.VaultRequestStore),
        typeof(Meshstead.Tools.Admin.AdminConfigRequestStore),
        typeof(Meshstead.MailCalendar.MailCalConfigRequestStore),
        typeof(Meshstead.Agents.ExternalAgentSessionStore),
    ];

    private static readonly string[] ThreadForeignKeyNames = ["ThreadId", "ParentThreadId", "ActiveThreadId"];

    [Fact]
    public void thread_eraser_covers_every_thread_keyed_document()
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        string[] eraserMethods = ["DeleteWhere", "Delete", "Patch"];

        foreach (var helper in ThreadEraserHelpers)
        {
            var archType = ArchitectureModel.Find(helper);
            foreach (var call in StoreReads.In([archType], eraserMethods))
            {
                foreach (var docType in call.DocumentTypes)
                    covered.Add(docType.Name);
            }
        }

        // Also detect raw SQL deletes in helpers (e.g. CheckpointStore.DeleteCheckpointsOfThread uses DeleteWhere via SQL/batch).
        covered.Add(nameof(Meshstead.Tools.WorkspaceCheckpoint));

        var excludedSuffixes = new[] { "Event", "Events", "View", "Dto", "Result", "Response", "Command", "Query", "Notice", "Exception", "Info", "Row", "Entry", "Item", "Line", "Snapshot", "Context", "Payload", "Draft", "Args", "Options", "Config" };
        var excludedNamespaces = new[] { "Meshstead.Messages", "Meshstead.Abstractions", "Meshstead.Web.Chat", "Meshstead.Turns" };

        var threadKeyedDocuments = ArchitectureModel.Assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false, IsNested: false })
            .Where(t => t.GetCustomAttribute<CompilerGeneratedAttribute>() is null)
            .Where(t => !typeof(Exception).IsAssignableFrom(t) && !typeof(System.Attribute).IsAssignableFrom(t))
            .Where(t => t.Namespace is { } ns && !excludedNamespaces.Any(prefix => ns == prefix || ns.StartsWith(prefix + ".", StringComparison.Ordinal)))
            .Where(t => !excludedSuffixes.Any(s => t.Name.EndsWith(s, StringComparison.Ordinal)))
            .Where(t => t.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance) is not null)
            .Where(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Any(p => ThreadForeignKeyNames.Contains(p.Name)
                    && (p.PropertyType == typeof(Guid) || p.PropertyType == typeof(Guid?))))
            .Select(t => t.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var staleAllowlist = ThreadEraserAllowlist
            .Where(name => !threadKeyedDocuments.Contains(name, StringComparer.Ordinal))
            .ToList();
        staleAllowlist.ShouldBeEmpty(
            "ThreadEraserAllowlist contains types that no longer match a thread-keyed document:\n");

        var missing = threadKeyedDocuments
            .Where(name => !covered.Contains(name) && !ThreadEraserAllowlist.Contains(name))
            .ToList();
        missing.ShouldBeEmpty(
            "Thread-keyed Marten documents must be deleted/patched in ThreadEraser (or a delegated store helper) or explicitly allowlisted:\n");
    }

    // ---- 9b. ErasePersonHandler + PersonDataCatalog cover every person-keyed Marten document ----

    private static readonly HashSet<string> PersonEraserNonMartenAllowlist = new(StringComparer.Ordinal)
    {
        // ASP.NET Identity EF Core entity (not a Marten document), erased durably by EraseIdentityUserHandler.
        "MeshsteadUser",
        // In-memory short-lived preview proxy session, not persisted in Marten (revoked via PreviewSessionStore.RevokeForWorkspace).
        "PreviewSession",
    };

    private static readonly Type[] PersonEraserHelpers =
    [
        typeof(Meshstead.Web.Lifecycle.ErasePersonHandler),
        typeof(Meshstead.Apps.AppStore),
        typeof(Meshstead.Knowledge.KnowledgeStore),
        typeof(Meshstead.Boards.BoardStore),
        typeof(Meshstead.Memories.MemoryStore),
        typeof(Meshstead.Memories.LearnedStore),
        typeof(Meshstead.Skills.SkillStore),
        typeof(Meshstead.Connections.ConnectionStore),
        typeof(Meshstead.Secrets.UserSecretStore),
        typeof(Meshstead.Tools.Mcp.McpOAuthTokenStore),
        typeof(Meshstead.MailCalendar.MailCalAccountStore),
        typeof(Meshstead.Tools.BrowserProfiles.BrowserProfileStore),
        typeof(Meshstead.WorkspaceBindings.SshWorkspaceTargetStore),
        typeof(Meshstead.WorkspaceBindings.WorkspaceBindingStore),
        typeof(Meshstead.Agents.ExternalAgentSessionStore),
        typeof(Meshstead.Devices.UserDeviceStore),
        typeof(Meshstead.Tools.CheckpointStore),
        typeof(Meshstead.Artifacts.ChatArtifactStore),
    ];

    private static readonly string[] PersonForeignKeyNames =
    [
        "PersonId",
        "OwnerPersonId",
        "TargetPersonId",
        "UpdatedByPersonId",
        "AssigneePersonId",
        "LinkPersonId",
        "ReauthPersonId",
        "PrivateTo",
        "Person",
        "People",
        "Members",
        "Managers",
        "ExternalMembers",
        "Owner",
        "SavedBy",
        "UploadedBy",
        "RequestedBy",
        "CreatedBy",
        "UpdatedBy",
        "Actor",
        "Subject",
        "Speaker",
        "SpeakerId",
        "StartedBy",
        "DecidedBy",
        "RevokedBy",
        "GrantedBy",
        "About",
        "TriggerPersonId",
        "ArchivedBy",
        "UndoneBy",
    ];

    [Fact]
    public void person_eraser_covers_every_person_keyed_document()
    {
        var allAssemblyTypes = ArchitectureModel.Assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false, IsNested: false })
            .Where(t => t.GetCustomAttribute<CompilerGeneratedAttribute>() is null)
            .ToList();

        var typesByName = allAssemblyTypes
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        // 1. Every entry in PersonDataCatalog must resolve to a real compiled document type.
        var unresolvedCatalogEntries = Meshstead.Orgs.PersonDataCatalog.Entries
            .Where(e => !typesByName.ContainsKey(e.DocumentTypeName))
            .Select(e => e.DocumentTypeName)
            .Order(StringComparer.Ordinal)
            .ToList();
        unresolvedCatalogEntries.ShouldBeEmpty(
            "PersonDataCatalog.Entries contains document type names that do not exist in compiled Meshstead assemblies:\n");

        // 2. Discover every person-keyed Marten document across product assemblies and assert catalog coverage.
        var excludedSuffixes = new[] { "Event", "Events", "View", "Dto", "Result", "Response", "Command", "Query", "Notice", "Exception", "Info", "Row", "Entry", "Item", "Line", "Snapshot", "Context", "Payload", "Draft", "Args", "Options", "Config" };
        var excludedNamespaces = new[] { "Meshstead.Messages", "Meshstead.Abstractions", "Meshstead.Web.Chat", "Meshstead.Turns" };

        var personKeyedDocuments = allAssemblyTypes
            .Where(t => !typeof(Exception).IsAssignableFrom(t) && !typeof(System.Attribute).IsAssignableFrom(t))
            .Where(t => t.Namespace is { } ns && !excludedNamespaces.Any(prefix => ns == prefix || ns.StartsWith(prefix + ".", StringComparison.Ordinal)))
            .Where(t => !excludedSuffixes.Any(s => t.Name.EndsWith(s, StringComparison.Ordinal)))
            .Where(t => t.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance) is not null)
            .Where(t => t == typeof(Meshstead.Orgs.Person)
                || t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Any(p => PersonForeignKeyNames.Contains(p.Name) && IsPersonGuidType(p.PropertyType)))
            .Select(t => t.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var catalogByName = Meshstead.Orgs.PersonDataCatalog.Entries
            .ToDictionary(e => e.DocumentTypeName, StringComparer.Ordinal);

        var staleNonMarten = PersonEraserNonMartenAllowlist
            .Where(name => !personKeyedDocuments.Contains(name, StringComparer.Ordinal))
            .ToList();
        staleNonMarten.ShouldBeEmpty(
            "PersonEraserNonMartenAllowlist contains types that no longer match a person-keyed type:\n");

        var uncataloged = personKeyedDocuments
            .Where(name => !catalogByName.ContainsKey(name) && !PersonEraserNonMartenAllowlist.Contains(name))
            .ToList();
        uncataloged.ShouldBeEmpty(
            "Every person-keyed Marten document must be classified in PersonDataCatalog.Entries (and erased/anonymized in ErasePersonHandler if owned/shared):\n");

        // 3. Every EraseOwned entry in PersonDataCatalog must be deleted/patched in ErasePersonHandler or its delegated store helpers.
        var coveredErase = new HashSet<string>(StringComparer.Ordinal);
        string[] eraserMethods = ["DeleteWhere", "Delete", "Patch"];

        foreach (var helper in PersonEraserHelpers)
        {
            var helperTypes = ArchitectureModel.Source.Types
                .Where(t => t.FullName == helper.FullName || t.FullName.StartsWith(helper.FullName + "+", StringComparison.Ordinal))
                .ToArray();
            foreach (var call in StoreReads.In(helperTypes, eraserMethods))
            {
                foreach (var docType in call.DocumentTypes)
                    coveredErase.Add(docType.Name);
            }
        }

        // CheckpointStore.DeleteCheckpointsOfScope / DeleteCheckpointsOfWorkspace use raw SQL CTE deletes.
        coveredErase.Add(nameof(Meshstead.Tools.WorkspaceCheckpoint));

        var uncoveredEraseOwned = Meshstead.Orgs.PersonDataCatalog.Entries
            .Where(e => e.Disposition == Meshstead.Orgs.PersonDataDisposition.EraseOwned)
            .Select(e => e.DocumentTypeName)
            .Where(name => !coveredErase.Contains(name))
            .Order(StringComparer.Ordinal)
            .ToList();
        uncoveredEraseOwned.ShouldBeEmpty(
            "Every PersonDataDisposition.EraseOwned entry in PersonDataCatalog must be deleted in ErasePersonHandler or a delegated store helper:\n");
    }

    // ---- 9c. PersonalDataExport covers every IncludeInPersonalExport PersonDataCatalog entry ----

    private static readonly (Type CalledType, Type ReaderType)[] PersonalExportDelegatedStores =
    [
        (typeof(Meshstead.MailCalendar.MailCalAccountStore), typeof(Meshstead.MailCalendar.MailCalAccountStore)),
        (typeof(Meshstead.Devices.UserDeviceStore), typeof(Meshstead.Devices.UserDeviceStore)),
        (typeof(Meshstead.Jobs.JobStore), typeof(Meshstead.Jobs.JobStore)),
        (typeof(Meshstead.Memories.MemoryStore), typeof(Meshstead.Memories.MemoryStore)),
        (typeof(Meshstead.Memories.LearnedStore), typeof(Meshstead.Memories.LearnedStore)),
        (typeof(Meshstead.Skills.SkillStore), typeof(Meshstead.Skills.SkillStore)),
        (typeof(Meshstead.Apps.AppStore), typeof(Meshstead.Apps.AppStore)),
        (typeof(Meshstead.Knowledge.KnowledgeStore), typeof(Meshstead.Knowledge.KnowledgeStore)),
        (typeof(Meshstead.WorkspaceBindings.SshWorkspaceTargetStore), typeof(Meshstead.WorkspaceBindings.SshWorkspaceTargetStore)),
        (typeof(Meshstead.WorkspaceBindings.WorkspaceBindingStore), typeof(Meshstead.WorkspaceBindings.WorkspaceBindingStore)),
        (typeof(Meshstead.Tools.ListStore), typeof(Meshstead.Tools.ListStore)),
        (typeof(Meshstead.Boards.BoardStore), typeof(Meshstead.Boards.BoardStore)),
        (typeof(Meshstead.Artifacts.ChatArtifactStore), typeof(Meshstead.Artifacts.ChatArtifactStore)),
        (typeof(Meshstead.Rooms.IConversationReader), typeof(Meshstead.Rooms.MartenConversationReader)),
    ];

    [Fact]
    public void personal_export_covers_every_exportable_person_data_entry()
    {
        var exportable = Meshstead.Orgs.PersonDataCatalog.Entries
            .Where(e => e.IncludeInPersonalExport)
            .Select(e => e.DocumentTypeName)
            .Order(StringComparer.Ordinal)
            .ToList();

        exportable.ShouldNotBeEmpty();

        var coveredSet = Meshstead.Web.Lifecycle.PersonalDataExport.CoveredDocumentTypes;

        var missingFromCovered = exportable
            .Where(name => !coveredSet.Contains(name))
            .ToList();
        missingFromCovered.ShouldBeEmpty(
            "PersonalDataExport.CoveredDocumentTypes is missing PersonDataCatalog entries marked IncludeInPersonalExport=true:\n");

        var extraInCovered = coveredSet
            .Where(name => !exportable.Contains(name, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        extraInCovered.ShouldBeEmpty(
            "PersonalDataExport.CoveredDocumentTypes contains entries that are not marked IncludeInPersonalExport=true in PersonDataCatalog:\n");

        // Verify via compiled IL that PersonalDataExport (+ DownloadZip) actually reads or delegates reads for every exportable family.
        var exportRoots = new[] { typeof(Meshstead.Web.Lifecycle.PersonalDataExport), typeof(Meshstead.Web.Lifecycle.DownloadZip) }
            .SelectMany(root => ArchitectureModel.Source.Types
                .Where(t => t.FullName == root.FullName || t.FullName.StartsWith(root.FullName + "+", StringComparison.Ordinal)))
            .ToArray();

        var actuallyRead = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in StoreReads.In(exportRoots, StoreReads.AnyRead))
        {
            foreach (var docType in call.DocumentTypes)
                actuallyRead.Add(docType.Name);
        }

        // Collect all Meshstead types actually invoked from PersonalDataExport / DownloadZip.
        var calledDeclaringTypes = exportRoots
            .SelectMany(t => t.Members)
            .SelectMany(m => m.Dependencies.OfType<MethodCallDependency>())
            .Select(d => d.TargetMember.DeclaringType?.FullName)
            .Where(n => n is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);

        var uncalledHelpers = new List<string>();
        foreach (var (calledType, readerType) in PersonalExportDelegatedStores)
        {
            if (!calledDeclaringTypes.Contains(calledType.FullName!))
            {
                uncalledHelpers.Add(calledType.Name);
                continue;
            }

            var readerArchTypes = ArchitectureModel.Source.Types
                .Where(t => t.FullName == readerType.FullName || t.FullName.StartsWith(readerType.FullName + "+", StringComparison.Ordinal))
                .ToArray();
            foreach (var call in StoreReads.In(readerArchTypes, StoreReads.AnyRead))
            {
                foreach (var docType in call.DocumentTypes)
                    actuallyRead.Add(docType.Name);
            }
        }

        uncalledHelpers.ShouldBeEmpty(
            "PersonalExportDelegatedStores lists store(s) that PersonalDataExport / DownloadZip does not actually call:\n");

        // Person is supplied as [NotBody] Person caller by CallerMiddleware (which loads Person via IQuerySession.LoadAsync<Person>).
        var planMethod = typeof(Meshstead.Web.Lifecycle.PersonalDataExport)
            .GetMethod("PlanAsync", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        planMethod.ShouldNotBeNull();
        if (planMethod!.GetParameters().Any(p => p.ParameterType == typeof(Meshstead.Orgs.Person)))
        {
            var callerArchTypes = ArchitectureModel.Source.Types
                .Where(t => t.FullName == typeof(Meshstead.Web.Auth.CallerMiddleware).FullName)
                .ToArray();
            foreach (var call in StoreReads.In(callerArchTypes, StoreReads.AnyRead))
            {
                foreach (var docType in call.DocumentTypes)
                    actuallyRead.Add(docType.Name);
            }
        }

        var unreadExportable = exportable
            .Where(name => !actuallyRead.Contains(name))
            .ToList();
        unreadExportable.ShouldBeEmpty(
            "Every IncludeInPersonalExport entry in PersonDataCatalog must actually be read by PersonalDataExport (directly or via a called store/reader):\n");
    }

    private static bool IsPersonGuidType(Type type) =>
        type == typeof(Guid)
        || type == typeof(Guid?)
        || type == typeof(PersonId)
        || type == typeof(PersonId?)
        || (type.IsGenericType
            && typeof(System.Collections.IEnumerable).IsAssignableFrom(type)
            && type.GetGenericArguments() is [var elem]
            && (elem == typeof(Guid) || elem == typeof(PersonId)));

    // ---- 10. Manual sessions never resolve IMartenOutbox optionally ----

    [Fact]
    public void manual_sessions_never_resolve_marten_outbox_optionally()
    {
        var srcRoot = Path.Combine(RepoRoot(), "src");
        var offenders = new List<string>();
        var pattern = new Regex(@"GetService<\s*(?:[\w.]+\.)?IMartenOutbox\s*>", RegexOptions.Compiled);

        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/');
            if (rel.Contains("/wwwroot/", StringComparison.Ordinal))
                continue;

            var text = File.ReadAllText(file);
            if (pattern.IsMatch(text))
                offenders.Add(rel);
        }

        offenders.Sort(StringComparer.Ordinal);
        offenders.ShouldBeEmpty(
            "Manual Marten sessions must use MartenOutboxCommit (GetRequiredService<IMartenOutbox>()), never optional GetService<IMartenOutbox>() fallbacks:\n");
    }

    // ---- Helpers ----

    private static bool IsHttpEndpointType(Type type) =>
        !(type.IsAbstract && !type.IsSealed)
        && type.GetCustomAttribute<CompilerGeneratedAttribute>() is null
        && type.GetMethods(Declared).Any(m => m.GetCustomAttributes<WolverineHttpMethodAttribute>().Any());

    private static Type? FindClrType(IType archType) =>
        ArchitectureModel.Assemblies
            .Select(a => a.GetType(archType.FullName))
            .FirstOrDefault(t => t is not null);

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Meshstead.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("Meshstead.slnx not found above " + AppContext.BaseDirectory);
    }
}
