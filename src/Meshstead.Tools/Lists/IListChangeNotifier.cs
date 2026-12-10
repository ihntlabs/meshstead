namespace Meshstead.Tools;

public static class ListChangeKinds
{
    public const string Created = "created";
    public const string Updated = "updated";
    public const string Deleted = "deleted";
}

/// <summary>Publishes org-scoped live change notifications when a SharedList is mutated.</summary>
public interface IListChangeNotifier
{
    Task ListChangedAsync(Guid orgId, Guid listId, string kind, CancellationToken ct = default);
}

public sealed class NullListChangeNotifier : IListChangeNotifier
{
    public Task ListChangedAsync(Guid orgId, Guid listId, string kind, CancellationToken ct = default) => Task.CompletedTask;
}
