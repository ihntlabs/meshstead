using ArchUnitNET.Loader;

namespace Meshstead.Web.Tests.Architecture;

// The read-path rules depend on telling session.Query<MessageRecord>() from session.Query<OtherType>().
// ArchUnitNET records a call's target as the open generic method, so this proves the type argument is still visible,
// in every shape the code uses: plain, async, lambda, closure, local function, through IDocumentSession.
// If a future ArchUnitNET stops resolving the instantiation, these fail and the rules' vacuity checks fail with them.
public class GenericInstantiationTests
{
    private static List<StoreRead> ReadsFromFixture() =>
        StoreReads.In(
            new ArchLoader().LoadAssemblies(typeof(GenericInstantiationTests).Assembly).Build().Types
                .Where(t => t.FullName == typeof(FixtureCaller).FullName),
            StoreReads.AnyRead).ToList();

    private static string[] Docs(string member) =>
        ReadsFromFixture().Where(r => r.Member == member).SelectMany(r => r.DocumentTypes).Select(t => t.Name).Distinct().Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void query_of_different_documents_in_one_method_are_told_apart() => Docs(nameof(FixtureCaller.Both)).ShouldBe(["FixtureDocA", "FixtureDocB"]);

    [Fact]
    public void the_same_method_name_resolves_to_the_document_it_was_given()
    {
        Docs(nameof(FixtureCaller.Query)).ShouldBe(["FixtureDocA"]);
        Docs(nameof(FixtureCaller.Load)).ShouldBe(["FixtureDocB"]);
        Docs(nameof(FixtureCaller.LoadMany)).ShouldBe(["FixtureDocB"]);
    }

    [Fact]
    public void lambdas_closures_and_local_functions_are_attributed_to_the_declaring_type()
    {
        Docs(nameof(FixtureCaller.Lambda)).ShouldContain("FixtureDocB");
        Docs(nameof(FixtureCaller.Closure)).ShouldBe(["FixtureDocA"]);
        Docs(nameof(FixtureCaller.Local)).ShouldBe(["FixtureDocB"]);
        ReadsFromFixture().ShouldAllBe(r => r.Caller.FullName == typeof(FixtureCaller).FullName);
    }

    [Fact]
    public void an_open_generic_argument_is_reported_as_unresolved_not_dropped()
    {
        // ArchUnitNET reports the open argument differently in a plain and in an async method; both must count as unresolved.
        ReadsFromFixture().Single(r => r.Member == nameof(FixtureCaller.Open)).IsUnresolved.ShouldBeTrue();
        ReadsFromFixture().Single(r => r.Member == nameof(FixtureCaller.OpenAsync)).IsUnresolved.ShouldBeTrue();
    }
}

public sealed class FixtureDocA { public Guid Id { get; set; } }
public sealed class FixtureDocB { public Guid Id { get; set; } }

public sealed class FixtureCaller
{
    public Task Query(IQuerySession s) => s.Query<FixtureDocA>().ToListAsync();
    public Task Load(IQuerySession s) => s.LoadAsync<FixtureDocB>(Guid.NewGuid());
    public Task LoadMany(IQuerySession s) => s.LoadManyAsync<FixtureDocB>(CancellationToken.None, [Guid.NewGuid()]);
    public async Task Both(IDocumentSession s) { await s.Query<FixtureDocA>().ToListAsync(); await s.Query<FixtureDocB>().ToListAsync(); }
    public Func<IQuerySession, Task> Lambda => s => s.Query<FixtureDocB>().ToListAsync();
    public async Task Closure(IQuerySession s, Guid id) { var f = async () => await s.LoadAsync<FixtureDocA>(id); await f(); }
    public async Task Local(IQuerySession s) { await L(); async Task L() => await s.LoadManyAsync<FixtureDocB>(CancellationToken.None, [Guid.NewGuid()]); }
    public Task Open<T>(IQuerySession s) where T : class => s.Query<T>().ToListAsync();
    public async Task OpenAsync<T>(IQuerySession s) where T : class => await s.Query<T>().ToListAsync();
}
