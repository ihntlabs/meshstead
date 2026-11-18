// Fixtures for SpecWiringTests.nothing_but_the_spec_base_calls_spec_assert, never run: two callers of Bobcat's SpecAssert, one in
// the global namespace and one in a namespace outside Meshstead. The guard must name both, which shows it reads every type in
// the assembly and not only those in a Meshstead namespace.

public static class GlobalNamespaceSpecAssertCaller
{
    public static void Claim() => Bobcat.SpecAssert.Check<int>("never run", 3, 0);
}

namespace SpecWiringFixtures
{
    public static class OutsideNamespaceSpecAssertCaller
    {
        public static void Claim() => Bobcat.SpecAssert.Fact(false, "never run");
    }
}
