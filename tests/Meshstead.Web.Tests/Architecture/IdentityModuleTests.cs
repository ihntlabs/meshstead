using ArchUnitNET.xUnitV3;
using Meshstead.Identity;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace Meshstead.Web.Tests.Architecture;

public class IdentityModuleTests
{
    private const string IdentityAssembly = "Meshstead.Identity";

    // Every other Meshstead namespace, however the assemblies are split: Identity is a leaf and knows nothing of the app.
    private const string AnythingElseInMeshstead = @"^Meshstead(?!\.Identity(\..*)?$)(\..*)?$";

    private const string EntityFramework =
        @"^(Microsoft\.EntityFrameworkCore|Microsoft\.AspNetCore\.Identity\.EntityFrameworkCore|Npgsql\.EntityFrameworkCore)(\..*)?$";

    [Fact]
    public void web_reaches_entity_framework_only_through_the_identity_project()
    {
        var web = ArchitectureModel.TypesIn("Meshstead.Web").ToList();
        web.ShouldNotBeEmpty("the rule would pass on an empty module");

        // Detection works: the model sees Web's dependencies on ASP.NET Core Identity (SignInManager, UserManager).
        web.SelectMany(t => t.Dependencies).Any(d => d.Target.FullName.StartsWith("Microsoft.AspNetCore.Identity.SignInManager", StringComparison.Ordinal))
            .ShouldBeTrue("no dependency from Web on SignInManager found; dependency detection is not working");

        // The pattern matches real EF namespaces, or the rule below guards nothing.
        ArchitectureModel.TypesIn(IdentityAssembly).SelectMany(t => t.Dependencies)
            .Any(d => System.Text.RegularExpressions.Regex.IsMatch(d.Target.Namespace.FullName, EntityFramework))
            .ShouldBeTrue("Identity's dependencies match no EF namespace; the pattern no longer describes EF");

        // Web compiles against EF's types through Identity's package references, so only a test can stop it using them.
        Types().That().ResideInAssembly(typeof(Program).Assembly)
            .Should().NotDependOnAnyTypesThat().ResideInNamespaceMatching(EntityFramework)
            .Because("Web registers and uses logins through Meshstead.Identity and ASP.NET Core Identity's managers, never through EF Core or IdentityDb queries")
            .Check(ArchitectureModel.Source);
    }

    [Fact]
    public void identity_module_depends_on_no_other_meshstead_code()
    {
        var identity = ArchitectureModel.TypesIn(IdentityAssembly).ToList();
        identity.ShouldNotBeEmpty("the rule would pass on an empty module");

        // The model sees Identity's real dependencies (it extends the ASP.NET Core Identity and EF types), so "none found" means none.
        identity.SelectMany(t => t.Dependencies).Any(d => d.Target.Namespace.FullName.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
            .ShouldBeTrue("no dependency from Identity on EF Core found; dependency detection is not working");

        // The pattern must match code that exists, or the rule below guards nothing.
        ArchitectureModel.Source.Types.Any(t => System.Text.RegularExpressions.Regex.IsMatch(t.Namespace.FullName, AnythingElseInMeshstead))
            .ShouldBeTrue("the namespace pattern matches no other Meshstead type; it no longer describes the app");

        Types().That().ResideInAssembly(typeof(IdentityDb).Assembly)
            .Should().NotDependOnAnyTypesThat().ResideInNamespaceMatching(AnythingElseInMeshstead)
            .Because("Meshstead.Identity is the EF stack for logins; the app depends on it, never the other way round")
            .Check(ArchitectureModel.Source);
    }
}
