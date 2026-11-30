using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test-only: a hub connection's context that records its abort. <see cref="WhenAborted"/> completes on the abort; a route closes
/// connections once its response is sent, which can be just after the request's task has returned to the test, so wait on it.
/// <paramref name="onAbort"/> runs at the abort, to note what else was true then.
/// </summary>
public sealed class RecordingConnection(Action? onAbort = null) : HubCallerContext
{
    private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Aborted => _aborted.Task.IsCompleted;

    /// <summary>True once aborted; false when <paramref name="within"/> (default 5 s) passes first.</summary>
    public async Task<bool> WhenAborted(TimeSpan? within = null) =>
        await Task.WhenAny(_aborted.Task, Task.Delay(within ?? TimeSpan.FromSeconds(5))) == _aborted.Task;

    public override string ConnectionId { get; } = Guid.NewGuid().ToString("N");
    public override string? UserIdentifier => null;
    public override ClaimsPrincipal? User => null;
    public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
    public override IFeatureCollection Features { get; } = new FeatureCollection();
    public override CancellationToken ConnectionAborted => CancellationToken.None;

    public override void Abort()
    {
        onAbort?.Invoke();
        _aborted.TrySetResult();
    }
}
