using Marten;
using Meshstead.Rooms;
using Npgsql;

namespace Meshstead.Web.Tests;

/// <summary>
/// Waits on a Postgres row lock: a request or a write held at a row another session has locked. The one lock wait new tests
/// share (a message's completion is waited for with a tracked session); some older test classes still keep copies of their own.
/// </summary>
public static class LockWaits
{
    /// <summary>The table every thread writer locks a row of: <c>FetchForExclusiveWriting</c> locks the thread's stream row.</summary>
    public const string StreamsTable = "mt_streams";

    /// <summary>
    /// The number of statements in this database that are waiting on a lock while touching <paramref name="table"/>: a writer
    /// held at that table's row, not any waiter there happens to be.
    /// </summary>
    public static async Task<long> WaitingOnLockAsync(this MeshsteadFixture f, string table = StreamsTable)
    {
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock' and pid <> pg_backend_pid() and query ilike '%' || $1 || '%'", connection);
        command.Parameters.AddWithValue(table);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Returns once a statement waits on a lock at <paramref name="table"/>, or once <paramref name="orDone"/> (the request or write
    /// that might wait) has finished, whichever comes first; after 20 s it throws, naming <paramref name="what"/>.
    /// </summary>
    public static async Task UntilWaitingOnLockAsync(this MeshsteadFixture f, string what, Task? orDone = null, string table = StreamsTable)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!(orDone?.IsCompleted ?? false) && await f.WaitingOnLockAsync(table) == 0)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(25);
        }
    }

    /// <summary>
    /// A request that is refused at the gate while another session holds the chat's stream lock answers at once: it never asked for
    /// the lock. (The wait is for the refusal, or for a statement stuck on a lock, whichever comes first; the assertion is the refusal.)
    /// </summary>
    public static async Task AssertRefusedWithoutTheLockAsync(this MeshsteadFixture f, Guid thread, Action<Scenario> request)
    {
        await using var holder = f.Host.DocumentStore().LightweightSession();
        _ = await holder.Events.FetchForExclusiveWriting<ConversationThread>(thread);

        var refused = f.Host.Scenario(request);
        await f.UntilWaitingOnLockAsync("the refusal, or a wait on the lock", orDone: refused);

        refused.IsCompleted.ShouldBeTrue("the gate refuses before the lock is asked for");
        await holder.DisposeAsync();
        await refused;
    }
}
