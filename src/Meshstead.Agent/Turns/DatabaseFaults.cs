using Npgsql;

namespace Meshstead.Turns;

/// <summary>
/// Which database failures are worth running again. Npgsql says so itself (<see cref="NpgsqlException.IsTransient"/>): a
/// connection that dropped or could not be opened, a command that timed out, a deadlock or serialization failure, a lock not
/// available, the server shutting down, starting up or out of connections, and the server's own resource and I/O errors
/// (disk full, out of memory, an I/O error), which are retried the same few times. A constraint violation, a syntax error, a
/// concurrency check or a bug is not transient, and a cancellation is not a database failure at all.
/// <para>
/// Marten and others wrap Npgsql's exception, so the chain of inner exceptions is walked from the outside in, and the first
/// of these that it meets decides: a cancellation (<see cref="OperationCanceledException"/>) means no, a transient
/// <see cref="NpgsqlException"/> means yes, and an <see cref="AggregateException"/> means yes when any exception inside it
/// does. So a cancellation that wraps a blip is not one, while a blip that wraps a cancellation, or sits beside one in an
/// aggregate, is; Npgsql itself never builds either of those (its cancellations come out on top).
/// </para>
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
