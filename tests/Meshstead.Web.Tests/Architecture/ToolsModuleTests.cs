using ArchUnitNET.Domain.Extensions;
using ArchUnitNET.xUnitV3;
using Meshstead.Connections;
using Meshstead.Search;
using Meshstead.Tools;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace Meshstead.Web.Tests.Architecture;

public class ToolsModuleTests
{
    private const string ToolsAssembly = "Meshstead.Tools";

    // The documents the tools module owns. People, orgs and rooms reach it as an OrgSnapshot.
    private static readonly Type[] OwnDocuments = [typeof(Artifact), typeof(SharedList), typeof(ToolRun), typeof(WorkspaceTaint), typeof(WorkspaceCheckpoint), typeof(TurnBaseline),
        typeof(SearchSetting), typeof(InternalDestination), typeof(DestinationAudit), typeof(Connection), typeof(SecretBlob), typeof(NetworkUse)];

    private const string AnotherModulesNamespaces = @"^Meshstead\.(Rooms|Agents|Turns|Providers|Addressing)(\..*)?$";

    [Fact]
    public void tools_module_reads_only_its_own_documents()
    {
        var tools = ArchitectureModel.TypesIn(ToolsAssembly).ToList();
        tools.ShouldNotBeEmpty("the rule would pass on an empty module");
        var reads = StoreReads.In(tools, StoreReads.AnyRead).ToList();

        // The rule must see the module's own reads, or the check below passes by matching nothing.
        foreach (var own in new[] { typeof(Artifact), typeof(SharedList), typeof(WorkspaceTaint), typeof(WorkspaceCheckpoint), typeof(InternalDestination), typeof(Connection), typeof(SecretBlob) })
            reads.Any(r => r.Names(own)).ShouldBeTrue($"no read of {own.Name} found in {ToolsAssembly}; the rule no longer recognises the module's reads");

        // A read whose type argument is an open generic parameter cannot be shown to be one of the module's own.
        var offenders = reads
            .Where(r => r.IsUnresolved || r.DocumentTypes.Any(t => OwnDocuments.All(o => o.FullName != t.FullName)))
            .Select(r => r.ToString())
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.ShouldBeEmpty("Meshstead.Tools may read only its own documents (Artifact, SharedList, ToolRun, WorkspaceTaint, WorkspaceCheckpoint, SearchSetting, InternalDestination, DestinationAudit, Connection, SecretBlob, NetworkUse); people, orgs and rooms reach it as an OrgSnapshot. Offending reads:\n");
    }

    [Fact]
    public void tools_module_never_depends_on_another_modules_types()
    {
        var tools = ArchitectureModel.TypesIn(ToolsAssembly).ToList();
        tools.ShouldNotBeEmpty("the rule would pass on an empty module");

        // Every named namespace must exist in the loaded architecture, or its entry guards nothing.
        foreach (var ns in new[] { "Rooms", "Agents", "Turns", "Providers", "Addressing" })
            ArchitectureModel.Source.Types.Any(t => t.Namespace.FullName == "Meshstead." + ns || t.Namespace.FullName.StartsWith("Meshstead." + ns + "."))
                .ShouldBeTrue($"no type in Meshstead.{ns}; the namespace was renamed, update this rule");

        // The dependency model sees the module's real dependencies (it uses Meshstead.Orgs' types), so "none found" means none.
        tools.SelectMany(t => t.Dependencies).Any(d => d.Target.Namespace.FullName.StartsWith("Meshstead.Orgs", StringComparison.Ordinal))
            .ShouldBeTrue("no dependency from Tools on Meshstead.Orgs found; dependency detection is not working");

        Types().That().ResideInAssembly(typeof(ListStore).Assembly)
            .Should().NotDependOnAnyTypesThat().ResideInNamespaceMatching(AnotherModulesNamespaces)
            .Because("Meshstead.Tools sees rooms, agents, turns and providers only through the contracts in Meshstead.Abstractions and Meshstead.Messages")
            .Check(ArchitectureModel.Source);
    }
}
