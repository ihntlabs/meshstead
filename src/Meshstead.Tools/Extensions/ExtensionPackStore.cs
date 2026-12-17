using Marten;
using Meshstead.Extensions;

namespace Meshstead.Tools.Extensions;

/// <summary>Org-scoped persistence queries for <see cref="ExtensionPack"/> documents.</summary>
public sealed class ExtensionPackStore(IDocumentStore store)
{
    public const string UniqueIndex = "extension_pack_org_slug";

    public async Task<IReadOnlyList<ExtensionPack>> ListAsync(OrgId org, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var list = await q.Query<ExtensionPack>()
            .Where(p => p.OrgId == org.Value)
            .ToListAsync(ct);
        return [.. list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Slug, StringComparer.Ordinal)];
    }

    public async Task<ExtensionPack?> FindBySlugAsync(OrgId org, string slug, CancellationToken ct)
    {
        if (!ExtensionPackRules.TryNormalizeSlug(slug, out var normalized, out _)) return null;
        await using var q = store.QuerySession();
        return await q.Query<ExtensionPack>()
            .Where(p => p.OrgId == org.Value && p.Slug == normalized)
            .SingleOrDefaultAsync(ct);
    }

    public async Task<int> CountAsync(OrgId org, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.Query<ExtensionPack>().CountAsync(p => p.OrgId == org.Value, ct);
    }
}
