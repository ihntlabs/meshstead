namespace Porchlight.Circles;

public interface ICircleSnapshotSource
{
    Task<CircleSnapshot> GetAsync(CircleId id, CancellationToken ct);
}
