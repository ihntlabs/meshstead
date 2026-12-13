using ArchUnitNET.Domain;
using ArchUnitNET.Domain.Dependencies;
using ArchUnitNET.Loader;
using ArchModel = ArchUnitNET.Domain.Architecture;
using Type = System.Type;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>The compiled production assemblies, loaded once for every architecture rule.</summary>
internal static class ArchitectureModel
{
    // Meshstead.Sandbox (the sandbox executable) is not loaded: Web.Tests does not reference it, and
    // LayoutTests pins its csproj free of Marten, Npgsql, Wolverine and EF Core, so it cannot query a document.
    public static readonly System.Reflection.Assembly[] Assemblies =
    [
        typeof(Meshstead.PersonId).Assembly,
        typeof(Meshstead.Identity.IdentityDb).Assembly,
        typeof(Meshstead.Messages.ExecuteTool).Assembly,
        typeof(Meshstead.Sandbox.Protocol.WorkspaceKey).Assembly,
        typeof(Meshstead.Rooms.MartenConversationReader).Assembly,
        typeof(Meshstead.Tools.ListStore).Assembly,
        typeof(Meshstead.Turns.RunTurnHandler).Assembly,
        typeof(Meshstead.Plugins.HomeAssistant.HomeAssistantPlugin).Assembly,
        typeof(Meshstead.Plugins.GitHub.GitHubPlugin).Assembly,
        typeof(Meshstead.Channels.Telegram.TelegramChannel).Assembly,
        typeof(Program).Assembly,
    ];

    private static readonly Lazy<ArchModel> Loaded = new(() => new ArchLoader().LoadAssemblies(Assemblies).Build());

    public static ArchModel Source => Loaded.Value;

    public static IEnumerable<IType> TypesIn(string assemblyName) =>
        Source.Types.Where(t => t.Assembly.Name == assemblyName);

    public static IType Find(Type type) =>
        Source.Types.SingleOrDefault(t => t.FullName == type.FullName)
        ?? throw new InvalidOperationException($"{type.FullName} is not in the loaded architecture; load its assembly in ArchitectureModel.");
}

/// <summary>One call to a generic document-store method, e.g. <c>session.Query&lt;MessageRecord&gt;()</c>.</summary>
/// <param name="Caller">The hand-written type the call is made from. Compiler-generated state machines,
/// closures and lambdas are folded into the type that declares them.</param>
/// <param name="Member">The calling member, for the failure message.</param>
/// <param name="Method">The store method's name, without its signature.</param>
/// <param name="DocumentTypes">The generic arguments of the call. Empty when the argument is itself an open generic
/// parameter (<c>Query&lt;T&gt;</c> inside a generic helper): the instantiation cannot be known from here.
/// ArchUnitNET reports that as no argument at all in an async method and as a GenericParameter in a plain one.</param>
internal sealed record StoreRead(IType Caller, string Member, string Method, IReadOnlyList<IType> DocumentTypes)
{
    public bool IsUnresolved => DocumentTypes.Count == 0 || DocumentTypes.Any(t => t is GenericParameter);
    public bool Names(Type document) => DocumentTypes.Any(t => t.FullName == document.FullName);
    public override string ToString() => $"{Caller.FullName}.{Member} calls {Method}<{string.Join(", ", DocumentTypes.Select(t => t.Name))}>";
}

internal static class StoreReads
{
    /// <summary>Reads that run a query over a document type.</summary>
    public static readonly IReadOnlyCollection<string> Queries = ["Query", "QueryAsync"];

    /// <summary>Every typed read from the document store: a query, or a load by id (direct or batched).</summary>
    public static readonly IReadOnlyCollection<string> AnyRead = ["Query", "QueryAsync", "LoadAsync", "LoadManyAsync", "Load", "LoadMany"];

    /// <summary>
    /// The generic calls to <paramref name="methods"/> made from <paramref name="callers"/>. ArchUnitNET records each call as a
    /// <see cref="MethodCallDependency"/> whose <c>TargetMemberGenericArguments</c> are the call site's real type arguments,
    /// so Query&lt;A&gt; and Query&lt;B&gt; are different reads.
    /// </summary>
    public static IEnumerable<StoreRead> In(IEnumerable<IType> callers, IReadOnlyCollection<string> methods) =>
        callers.SelectMany(caller => caller.Members.SelectMany(member => member.Dependencies
            .OfType<MethodCallDependency>()
            .Where(call => call.TargetMember.IsGeneric && methods.Contains(MethodName(call.TargetMember.Name)))
            .Select(call => new StoreRead(caller, MemberName(member.Name), MethodName(call.TargetMember.Name),
                call.TargetMemberGenericArguments.Select(a => a.Type).ToList()))))
            .Distinct();

    // ArchUnitNET names a method with its signature: "LoadAsync(System.Guid,System.Threading.CancellationToken)".
    private static string MethodName(string name) => MemberName(name);
    private static string MemberName(string name) => name.Split('(')[0];
}

/// <summary>"Only <see cref="AllowedReader"/> (and any <see cref="AdditionalReaders"/>) may read <see cref="Document"/>" by one of <see cref="Methods"/>.</summary>
internal sealed record ReadRule(Type Document, Type AllowedReader, IReadOnlyCollection<string> Methods, string Why, IReadOnlyList<Type>? AdditionalReaders = null)
{
    public string Name => Document.Name;

    // A hand-written nested type of an allowed reader is part of the reader.
    private bool IsReader(IType caller)
    {
        if (Matches(caller, AllowedReader)) return true;
        if (AdditionalReaders is not null)
        {
            foreach (var r in AdditionalReaders)
            {
                if (Matches(caller, r)) return true;
            }
        }
        return false;
    }

    private static bool Matches(IType caller, Type reader) =>
        caller.FullName == reader.FullName || caller.FullName.StartsWith(reader.FullName + "+", StringComparison.Ordinal);

    // The product assemblies unless a test hands in the types of its own fixtures (to prove the rule reports a violation).
    private IEnumerable<StoreRead> Reads(IEnumerable<IType>? callers = null) =>
        StoreReads.In(callers ?? ArchitectureModel.Source.Types, Methods).Where(r => r.Names(Document));

    /// <summary>The reader's own reads. Must not be empty, or the rule below would pass by matching nothing.</summary>
    public IReadOnlyList<StoreRead> ReadsByReader() => Reads().Where(r => IsReader(r.Caller)).ToList();

    public IReadOnlyList<string> Violations(IEnumerable<IType>? callers = null) =>
        Reads(callers).Where(r => !IsReader(r.Caller)).Select(r => r.ToString()).Order(StringComparer.Ordinal).ToList();
}
