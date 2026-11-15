using Npgsql;

namespace Meshstead.Turns;

/// <summary>
/// Which database failures are worth running again: a connection that dropped or could not be opened, a command that timed
/// out, a deadlock or serialization failure, the server shutting down or out of connections. Npgsql says so itself
/// (<see cref="NpgsqlException.IsTransient"/>); Marten and others wrap its exception, so the whole chain of inner exceptions
/// is looked at. A constraint violation, a syntax error, a concurrency check or a bug is not transient, and a cancellation is
/// not a database failure at all.
/// <para>
/// One rule, read in three places: Wolverine's retry of a whole message (Program.cs), <see cref="CommitRetry"/> around a
/// turn's own commit, and a step's catch before its model call (<see cref="DecideNextHandler"/>, <see cref="CompactThreadHandler"/>),
/// which lets such a fault go to the first rather than fail the turn.
/// </para>
/// </summary>
public static class DatabaseFaults
{
    public static bool IsTransient(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            if (x is OperationCanceledException) return false;
            if (x is NpgsqlException { IsTransient: true }) return true;
            if (x is AggregateException all) return all.InnerExceptions.Any(IsTransient);
        }
        return false;
    }
}
