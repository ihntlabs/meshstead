using System.Reflection;
using ArchUnitNET.Loader;
using Bobcat;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// Trap: without Bobcat's generator (or with a spec that names no step), a specification records nothing and passes with no
/// steps at all, so a test that cannot render cannot fail on what it says either. This finds every test in a
/// <see cref="BobcatFeatureAttribute"/> class and requires the generator to have registered at least one step for it: a marker
/// comment or a step helper.
/// </summary>
public class SpecWiringTests
{
    [Fact]
    public void every_specification_in_the_suite_has_steps_to_render()
    {
        var specs = SpecMethods().ToList();
        specs.ShouldNotBeEmpty("control: the suite has specifications");

        var known = DeclaredSteps.KnownScenarios.Concat(PlannedSteps.KnownScenarios).Distinct().ToList();
        var withSteps = known.Where(id => DeclaredSteps.For(id).Count() + PlannedSteps.For(id).Count() > 0).ToList();
        var missing = specs.Where(s => !withSteps.Any(id => Names(id, s.Identity))).Select(s => $"{s.Method} ({s.Identity})").ToList();

        missing.ShouldBeEmpty(
            $"each specification needs steps the generator registered; it registered {withSteps.Count} of {known.Count} known: " +
            string.Join("; ", known.Take(20)));
    }

    /// <summary>
    /// Every class of specs on <see cref="MeshsteadSpec"/> is a <see cref="BobcatFeatureAttribute"/>. Without it, a <c>[Fact]</c> or
    /// <c>[Theory]</c> in the class is never recorded: it renders nothing, and its claims only throw. (A <c>[BobcatSpec]</c> opens a
    /// recording of its own, under a feature named after the class.)
    /// </summary>
    [Fact]
    public void every_class_of_specs_is_a_feature()
    {
        var specClasses = typeof(SpecWiringTests).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(MeshsteadSpec)) && !t.IsAbstract)
            .Where(t => t.GetMethods().Any(m => m.GetCustomAttributes(inherit: true).Any(a => a is Xunit.v3.IFactAttribute)))
            .ToList();
        specClasses.ShouldNotBeEmpty("control: there are classes of specs");

        specClasses.Where(t => !t.IsDefined(typeof(BobcatFeatureAttribute), inherit: false)).Select(t => t.Name).ShouldBeEmpty();
    }

    /// <summary>By name, so this test does not depend on the type itself.</summary>
    private const string SpecAssertType = "Bobcat.SpecAssert";

    /// <summary>
    /// Outside a recording, Bobcat's <see cref="SpecAssert"/> records nothing and throws nothing, so a plain test whose claims go
    /// through it passes whatever it claims. Claims go through <see cref="MeshsteadSpec"/>'s, which throw there; nothing else in
    /// the suite calls <see cref="SpecAssert"/>. Read from the compiled code: a lambda, a closure or an async method counts as
    /// its declaring type. Every type in the assembly is read; the two fixtures in <c>SpecAssertCallerFixtures.cs</c> (the global
    /// namespace and a namespace outside Meshstead) are the control that it is.
    /// </summary>
    [Fact]
    public void nothing_but_the_spec_base_calls_spec_assert()
    {
        // Every type, the generator's own (Bobcat.Generated) included: none of those calls SpecAssert.
        var callers = new ArchLoader().LoadAssemblies(typeof(SpecWiringTests).Assembly).Build().Types
            .Where(t => t.Dependencies.Any(d => d.Target.FullName == SpecAssertType))
            .Select(t => t.FullName.Split('+', '/')[0])
            .Distinct().Order(StringComparer.Ordinal).ToList();

        string[] expected =
        [
            typeof(MeshsteadSpec).FullName!,
            typeof(global::GlobalNamespaceSpecAssertCaller).FullName!,
            typeof(global::SpecWiringFixtures.OutsideNamespaceSpecAssertCaller).FullName!,
        ];
        callers.ShouldBe(expected.Order(StringComparer.Ordinal).ToList());

        // Bobcat's other claim API, Wolverine.Bobcat.Verdicts, is internal, so nothing here can call it. If an upgrade makes it
        // public, this fails, and the rule above has to cover it too.
        typeof(Wolverine.Bobcat.WolverineSpec).Assembly.GetType("Wolverine.Bobcat.Verdicts", throwOnError: true)!.IsPublic.ShouldBeFalse();
    }

    /// <summary>Every test method of every <see cref="BobcatFeatureAttribute"/> class, with the identity Bobcat gives it.</summary>
    private static IEnumerable<(string Method, string Identity)> SpecMethods()
    {
        foreach (var type in typeof(SpecWiringTests).Assembly.GetTypes())
        {
            var feature = type.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType == typeof(BobcatFeatureAttribute));
            if (feature is null || type.IsAbstract) continue;
            var title = feature.ConstructorArguments.FirstOrDefault().Value as string ?? type.Name;
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (method.GetCustomAttributes(inherit: true).Any(a => a is Xunit.v3.IFactAttribute))
                    yield return ($"{type.Name}.{method.Name}", $"{title}/{method.Name.Replace('_', ' ')}");
        }
    }

    /// <summary>An identity names the spec, or one row of it (a theory's row adds " (…)" or " […]").</summary>
    private static bool Names(string id, string spec) =>
        id.Equals(spec, StringComparison.OrdinalIgnoreCase)
        || id.StartsWith(spec + " (", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith(spec + " [", StringComparison.OrdinalIgnoreCase);
}
