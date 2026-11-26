using Marten.Services;
using Meshstead.Orgs;
using Meshstead.Messages;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

/// <summary>
/// Helpers for the list tools: who is speaking where, seeding a list straight into the store, reading every list
/// back, and running one <see cref="ExecuteTool"/> on the host.
/// </summary>
public static class ListTestData
{
    /// <summary>A turn's context: the org, the room, the speaker and who the turn speaks to.</summary>
    public sealed record Where(Guid Org, Guid Room, Guid Speaker, Guid[] Audience, string Agent = "jules")
    {
        public TurnContextWire Wire(Guid thread, Guid turn) => new(Org, Room, thread, Speaker, [.. Audience], Agent, turn);
        public TurnContext Context() => Wire(Guid.NewGuid(), Guid.NewGuid()).ToContext();
    }

    public static async Task<Guid> OrgOfAsync(this MeshsteadFixture f, Guid person)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Person>(person))!.OrgId;
    }

    /// <summary>Test-only: stores a list straight into the store, bypassing the tools.</summary>
    public static async Task<SharedList> SeedListAsync(this MeshsteadFixture f, Guid org, string scope, string name, Guid addedBy,
        params string[] items)
    {
        var list = new SharedList
        {
            Id = Guid.NewGuid(),
            OrgId = org,
            Name = name,
            NameKey = ListStore.KeyFor(name),
            Scope = scope,
            Items = [.. items.Select(t => new ListItem { Text = t, AddedAt = DateTimeOffset.UtcNow, AddedBy = addedBy })],
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Insert(list);
        await session.SaveChangesAsync();
        return list;
    }

    public static async Task<List<SharedList>> AllListsAsync(this MeshsteadFixture f)
    {
        await using var q = f.Query();
        return [.. await q.Query<SharedList>().ToListAsync()];
    }

    public static ExecuteTool ListCall(this Where where, string tool, string args, Guid? turn = null, string callId = "call_1",
        bool approved = false, string? approvedTarget = null, Guid? threadId = null)
    {
        var t = turn ?? Guid.NewGuid();
        var thread = threadId ?? Guid.NewGuid();
        return new ExecuteTool(thread, t, 1, new ToolCall(callId, tool, args), where.Wire(thread, t),
            DateTimeOffset.UtcNow.AddMinutes(1), approved, approvedTarget);
    }

    /// <summary>Runs the message on the host and returns the one reply it cascaded.</summary>
    public static async Task<object> ExecuteListAsync(this MeshsteadFixture f, ExecuteTool cmd)
    {
        await f.EnsureThreadAsync(cmd.ThreadId);
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .Where(m => m is ToolExecuted or ToolApprovalNeeded).Distinct().ShouldHaveSingleItem();
    }

    public static async Task<ToolExecuted> ExecutedListAsync(this MeshsteadFixture f, ExecuteTool cmd) =>
        (await f.ExecuteListAsync(cmd)).ShouldBeOfType<ToolExecuted>();

    /// <summary>Runs the message through the bus without tracking, so several can run side by side.</summary>
    public static async Task<ToolExecuted> InvokeListAsync(this MeshsteadFixture f, ExecuteTool cmd)
    {
        await f.EnsureThreadAsync(cmd.ThreadId);
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync<ToolExecuted>(cmd, timeout: TimeSpan.FromSeconds(30));
    }
}

/// <summary>
/// A gate on saving one document type, for the concurrency tests. Armed, it holds the first save of a <typeparamref name="T"/> until
/// a second save of one arrives, and holds that second save until the first has committed. Both have read the document
/// before either wrote, so the second writes over a version that is gone. Disarmed after that one round; retries
/// pass freely. Every wait is bounded, so a broken gate fails the test instead of hanging it.
/// </summary>
public sealed class SaveGate<T> : IDocumentSessionListener where T : notnull
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly Lock _lock = new();
    private bool _armed;
    private int _arrivals;
    private IDocumentSession? _first;
    private TaskCompletionSource _secondArrived = New();
    private TaskCompletionSource _firstCommitted = New();
    private TaskCompletionSource _firstArrived = New();

    /// <summary>How many saves the gate held (2 once it has done its work).</summary>
    public int Held { get { lock (_lock) return _arrivals; } }

    /// <summary>The session of the save that arrived first (it commits first; the second to arrive is the one that loses), or null.</summary>
    public IDocumentSession? First { get { lock (_lock) return _first; } }

    /// <summary>Completes when the first save is being held (so a test can start the second without polling); replaced by <see cref="Arm"/>.</summary>
    public Task FirstHeld { get { lock (_lock) return _firstArrived.Task; } }

    public void Arm()
    {
        lock (_lock)
        {
            _armed = true;
            _arrivals = 0;
            _first = null;
            _secondArrived = New();
            _firstCommitted = New();
            _firstArrived = New();
        }
    }

    public void Disarm()
    {
        lock (_lock)
        {
            _armed = false;
            _secondArrived.TrySetResult();
            _firstCommitted.TrySetResult();
        }
    }

    public async Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        if (!session.PendingChanges.AllChangedFor<T>().Any() && !session.PendingChanges.InsertsFor<T>().Any()) return;

        Task wait;
        lock (_lock)
        {
            if (!_armed) return;
            _arrivals++;
            if (_arrivals == 1)
            {
                _first = session;
                _firstArrived.TrySetResult();
                wait = _secondArrived.Task;
            }
            else
            {
                _armed = false;
                _secondArrived.TrySetResult();
                wait = _firstCommitted.Task;
            }
        }
        await wait.WaitAsync(Wait, token);
    }

    public Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
    {
        lock (_lock)
            if (ReferenceEquals(session, _first)) _firstCommitted.TrySetResult();
        return Task.CompletedTask;
    }

    public void DocumentLoaded(object id, object document) { }
    public void DocumentAddedForStorage(object id, object document) { }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
