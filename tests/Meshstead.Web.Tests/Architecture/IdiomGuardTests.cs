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
/// Pure DB-less ratcheting idiom guards for Wolverine 6 and Marten 9.
/// Each rule starts green with explicit documented permanent exceptions and temporary M1/M2 allowlists,
/// plus stale-allowlist assertions so allowlists must shrink as M1/M2 remediation lands.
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
        "DeleteAttachmentEndpoint",
        "DeleteProviderEndpoint",
    };

    private static readonly HashSet<string> TemporarySaveChangesAllowlist = new(StringComparer.Ordinal)
    {
        // M2: Knowledge & channel endpoints and EmbedKnowledgeDocumentHandler.
        "CreateKnowledgeCollectionEndpoint",
        "DeleteAgentDiscordChannelEndpoint",
        "DeleteAgentTelegramChannelEndpoint",
        "DeleteDiscordChannelEndpoint",
        "DeleteKnowledgeCollectionEndpoint",
        "DeleteKnowledgeDocumentEndpoint",
        "DeleteTelegramChannelEndpoint",
        "DeltaSyncApplyEndpoint",
        "EmbedKnowledgeDocumentHandler",
        "KnowledgeUploadEndpoint",
        "PutKnowledgeSourceEndpoint",
        "UpdateKnowledgeCollectionEndpoint",
        "UpsertKnowledgeDocumentEndpoint",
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

        var unexpected = callers
            .Where(c => !PermanentSaveChangesExceptions.Contains(c) && !TemporarySaveChangesAllowlist.Contains(c))
            .ToList();
        unexpected.ShouldBeEmpty(
            "Wolverine endpoints/handlers taking IDocumentSession must rely on AutoApplyTransactions() instead of calling SaveChangesAsync():\n");

        var stale = TemporarySaveChangesAllowlist.Where(a => !callers.Contains(a)).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty(
            "TemporarySaveChangesAllowlist contains entries that no longer call SaveChangesAsync(); remove them:\n");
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

        // Collect methods on this type that inject IDocumentSession directly.
        var sessionMethods = clr.GetMethods(Declared)
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(IDocumentSession)))
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);

        if (sessionMethods.Count == 0)
            return false;

        // Check ArchUnitNET MethodCallDependencies on those methods (ArchUnitNET folds async state machines into the declaring method/type).
        foreach (var member in archType.Members)
        {
            var memberName = member.Name.Split('(')[0];
            if (!sessionMethods.Contains(memberName))
                continue;

            var callsSave = member.Dependencies
                .OfType<MethodCallDependency>()
                .Any(call =>
                    call.TargetMember.Name.StartsWith("SaveChangesAsync(", StringComparison.Ordinal)
                    && call.TargetMember.DeclaringType?.FullName is "Marten.IDocumentSession" or "JasperFx.Core.IDocumentOperations");

            if (callsSave)
                return true;
        }

        return false;
    }

    // ---- 2. No [WolverineGet] depends directly or transitively on IDocumentSession without [NonTransactional] ----

    private static readonly HashSet<string> TemporaryTransactionalGetAllowlist = new(StringComparer.Ordinal)
    {
        // M1: ListBoardsEndpoint injects BoardStore (which wraps IDocumentSession).
        "ListBoardsEndpoint.LoadAsync",
    };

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
                if (method.GetParameters().Any(p => DependsOnDocumentSession(p.ParameterType)))
                    offenders.Add($"{type.Name}.{method.Name}");
            }
        }

        var distinct = offenders.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var unexpected = distinct.Where(o => !TemporaryTransactionalGetAllowlist.Contains(o)).ToList();
        unexpected.ShouldBeEmpty(
            "[WolverineGet] endpoints must use IQuerySession (or [NonTransactional]), never IDocumentSession directly or transitively:\n");

        var stale = TemporaryTransactionalGetAllowlist.Where(a => !distinct.Contains(a)).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty(
            "TemporaryTransactionalGetAllowlist contains entries that no longer depend on IDocumentSession; remove them:\n");
    }

    private static bool DependsOnDocumentSession(Type root)
    {
        var visited = new HashSet<Type>();
        var queue = new Queue<Type>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current))
                continue;

            if (current == typeof(IDocumentSession))
                return true;

            if (current.Assembly.GetName().Name?.StartsWith("Meshstead", StringComparison.Ordinal) != true)
                continue;

            foreach (var ctor in current.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                foreach (var param in ctor.GetParameters())
                    queue.Enqueue(param.ParameterType);
            }
        }

        return false;
    }

    // ---- 3. Every Marten Saga subclass uses optimistic concurrency ----

    private static readonly HashSet<string> TemporarySagaConcurrencyAllowlist = new(StringComparer.Ordinal)
    {
        // M1: Add .UseOptimisticConcurrency(true) on opts.Schema.For<CardWorkflowSaga>().
        "CardWorkflowSaga",
    };

    [Fact]
    public void every_marten_saga_uses_optimistic_concurrency()
    {
        var programText = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Meshstead.Web", "Program.cs"));

        var sagas = ArchitectureModel.Assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(Saga).IsAssignableFrom(t))
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal)
            .ToList();

        sagas.ShouldNotBeEmpty();

        var missing = sagas
            .Where(name => !Regex.IsMatch(
                programText,
                $@"For<{Regex.Escape(name)}>\(\)[^\;]*\.UseOptimisticConcurrency\(true\)",
                RegexOptions.Singleline))
            .ToList();

        var unexpected = missing.Where(m => !TemporarySagaConcurrencyAllowlist.Contains(m)).ToList();
        unexpected.ShouldBeEmpty(
            "Every Marten Saga must configure .UseOptimisticConcurrency(true) in Program.cs:\n");

        var stale = TemporarySagaConcurrencyAllowlist.Where(a => !missing.Contains(a)).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty(
            "TemporarySagaConcurrencyAllowlist contains sagas that now enable optimistic concurrency; remove them:\n");
    }

    // ---- 4. No raw Events.Append on ConversationThread outside FetchForExclusiveWriting ----

    private static readonly HashSet<string> TemporaryRawThreadAppendAllowlist = new(StringComparer.Ordinal)
    {
        // M1: Replace raw session.Events.Append(threadId, ...) at lines 141, 629 with FetchForExclusiveWriting<ConversationThread>.
        "src/Meshstead.Agent/Boards/CardWorkflowSaga.cs",
    };

    [Fact]
    public void no_raw_events_append_on_conversation_thread()
    {
        var srcRoot = Path.Combine(RepoRoot(), "src");
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            if (Regex.IsMatch(text, @"\bEvents\.Append(?:Optimistic)?\s*\(\s*threadId\b"))
            {
                var rel = Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/');
                offenders.Add(rel);
            }
        }

        offenders.Sort(StringComparer.Ordinal);
        var unexpected = offenders.Where(o => !TemporaryRawThreadAppendAllowlist.Contains(o)).ToList();
        unexpected.ShouldBeEmpty(
            "ConversationThread writes must use FetchForExclusiveWriting<ConversationThread>, never raw Events.Append(threadId, ...):\n");

        var stale = TemporaryRawThreadAppendAllowlist.Where(a => !offenders.Contains(a)).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty(
            "TemporaryRawThreadAppendAllowlist contains files that no longer use raw Events.Append(threadId, ...); remove them:\n");
    }

    // ---- 5. Multi-endpoint classes must consume class-level LoadAsync/Validate/Before outputs ----

    private static readonly HashSet<string> TemporaryMultiEndpointBeforeAllowlist = new(StringComparer.Ordinal)
    {
        // M2: Split MemoryReconciliationEndpoints into GetMemoryReconciliationEndpoint & RunMemoryReconciliationEndpoint.
        "MemoryReconciliationEndpoints",
    };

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
        var unexpected = offenders.Where(o => !TemporaryMultiEndpointBeforeAllowlist.Contains(o)).ToList();
        unexpected.ShouldBeEmpty(
            "Multi-endpoint classes with class-level LoadAsync/Validate/Before must consume its outputs in every endpoint method (or split into 1-endpoint classes):\n");

        var stale = TemporaryMultiEndpointBeforeAllowlist.Where(a => !offenders.Contains(a)).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty(
            "TemporaryMultiEndpointBeforeAllowlist contains classes that now consume all outputs or were split; remove them:\n");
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

    private static readonly HashSet<string> TemporaryMissingMessageIdentityAllowlist = new(StringComparer.Ordinal)
    {
        // M1: 7 BoardDispatchMessages + EmbedKnowledgeDocument + SlackSocketConfigChanged.
        "DispatchCard",
        "CardTurnParked",
        "CardTurnEnded",
        "CardManuallyMoved",
        "CardStallTimeout",
        "CardCommentAdded",
        "CardSubagentCompleted",
        "EmbedKnowledgeDocument",
        "SlackSocketConfigChanged",
    };

    [Fact]
    public void durable_messages_carry_message_identity()
    {
        var messageTypes = MessagesAssembly.GetTypes()
            .Where(t => t.IsPublic && (t.IsClass || t.IsValueType) && !t.IsEnum && !t.IsAbstract)
            .Where(t => !NonMessageWireDtos.Contains(t.Name))
            .Append(WebAssembly.GetType("Meshstead.Web.Channels.SlackSocketConfigChanged", throwOnError: true)!)
            .ToList();

        var missing = messageTypes
            .Where(t => t.GetCustomAttribute<MessageIdentityAttribute>() is null)
            .Select(t => t.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var unexpected = missing.Where(m => !TemporaryMissingMessageIdentityAllowlist.Contains(m)).ToList();
        unexpected.ShouldBeEmpty(
            "Every durable message in Meshstead.Messages (and durable-routed messages) must carry [MessageIdentity(\"meshstead.*.v1\")]:\n");

        var stale = TemporaryMissingMessageIdentityAllowlist.Where(a => !missing.Contains(a)).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty(
            "TemporaryMissingMessageIdentityAllowlist contains messages that now carry [MessageIdentity]; remove them:\n");
    }

    // ---- 7. No Wolverine HTTP endpoint injects IMessageBus ----

    private static readonly HashSet<string> PermanentMessageBusExceptions = new(StringComparer.Ordinal)
    {
        // Correlation-ID middleware only attaches X-Correlation-ID when IMessageBus is injected.
        "DeleteRoomEndpoint",
    };

    private static readonly HashSet<string> TemporaryMessageBusAllowlist = new(StringComparer.Ordinal)
    {
        // M2: Replace IMessageBus.PublishAsync with cascading OutgoingMessages.
        "DeltaSyncApplyEndpoint",
        "KnowledgeUploadEndpoint",
        "ReembedAllKnowledgeEndpoint",
        "ReembedKnowledgeCollectionEndpoint",
        "UpsertKnowledgeDocumentEndpoint",
    };

    [Fact]
    public void http_endpoints_do_not_inject_message_bus()
    {
        var offenders = WebAssembly.GetTypes()
            .Where(IsHttpEndpointType)
            .Where(t => t.GetMethods(Declared).Any(m =>
                (m.GetCustomAttributes<WolverineHttpMethodAttribute>().Any()
                    || m.Name is "LoadAsync" or "Load"
                    || m.Name.StartsWith("Validate", StringComparison.Ordinal)
                    || m.Name.StartsWith("Before", StringComparison.Ordinal))
                && m.GetParameters().Any(p => p.ParameterType == typeof(IMessageBus))))
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal)
            .ToList();

        var unexpected = offenders
            .Where(o => !PermanentMessageBusExceptions.Contains(o) && !TemporaryMessageBusAllowlist.Contains(o))
            .ToList();
        unexpected.ShouldBeEmpty(
            "Wolverine HTTP endpoints must return OutgoingMessages instead of injecting IMessageBus:\n");

        var stale = TemporaryMessageBusAllowlist.Where(a => !offenders.Contains(a)).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty(
            "TemporaryMessageBusAllowlist contains endpoints that no longer inject IMessageBus; remove them:\n");
    }

    // ---- 8. No IQuerySession-only handler returns OutgoingMessages without IDocumentSession or [Transactional] ----

    private static readonly HashSet<string> TemporaryQueryOnlyOutboxAllowlist = new(StringComparer.Ordinal)
    {
        // M1: Switch IQuerySession -> IDocumentSession so AutoApplyTransactions() wraps the chain in a transaction & outbox.
        "RoomArchivedHandler",
        "RoomPeopleChangedHandler",
        // M2: Replace manual q.LoadAsync<Room> with [Entity("RoomId", Required = false)] Room? room.
        "MemoryAddedHandler",
    };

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
        var unexpected = offenders.Where(o => !TemporaryQueryOnlyOutboxAllowlist.Contains(o)).ToList();
        unexpected.ShouldBeEmpty(
            "Handlers returning OutgoingMessages with IQuerySession (no IDocumentSession or [Transactional]) bypass the Marten outbox transaction:\n");

        var stale = TemporaryQueryOnlyOutboxAllowlist.Where(a => !offenders.Contains(a)).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty(
            "TemporaryQueryOnlyOutboxAllowlist contains handlers that now use IDocumentSession or [Transactional]; remove them:\n");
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
