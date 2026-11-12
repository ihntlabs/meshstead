namespace Meshstead.Orgs;

public interface IOrgSnapshotSource
{
    Task<OrgSnapshot> GetAsync(OrgId id, CancellationToken ct);
}
