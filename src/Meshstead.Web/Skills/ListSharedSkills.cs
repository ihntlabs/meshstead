using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class ListSharedSkillsEndpoint
{
    /// <summary>
    /// Loads live <c>library</c>-scoped shared skills visible to <paramref name="caller"/> (<see cref="SkillStore.ListLibraryForViewerAsync"/>),
    /// plus the bundled skills. Skills are read through <see cref="SkillStore"/> only (<c>ReadPathTests</c>).
    /// </summary>
    public static Task<SkillListing> LoadAsync([NotBody] Person caller, IQuerySession session, IBundledSkills bundled,
        CancellationToken ct) =>
        SkillStore.ListLibraryForViewerAsync(session, bundled, caller, ct);

    /// <summary>The org's shared skills the caller may see, plus the bundled ones.</summary>
    [NonTransactional]
    [WolverineGet("/api/skills/shared")]
    public static SkillsView Get([NotBody] SkillListing listing, [NotBody] Person caller) =>
        SkillViews.List(listing, caller);
}
