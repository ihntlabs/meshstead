using Marten;
using Marten.Services;
using Npgsql;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test-only: set as the store's logger, it makes the next read of a workspace's record (<c>WorkspaceTaint</c>) after <see cref="Arm"/>
/// fail as a dropped connection would, once, and every read after it succeed. Inert until armed; a session that sets its own logger
/// (<see cref="QueryCounter"/>) is not affected.
/// </summary>
public sealed class FailOneTaintRead : IMartenLogger
{
    private int _armed;

    /// <summary>Makes the next read of a workspace record fail, once.</summary>
    public void Arm() => Interlocked.Exchange(ref _armed, 1);

    /// <summary>Whether it is still waiting to fail a read.</summary>
    public bool Armed => Volatile.Read(ref _armed) == 1;

    /// <summary>Installs it as <paramref name="store"/>'s logger, once, and returns it.</summary>
    public static FailOneTaintRead On(IDocumentStore store)
    {
        var options = ((DocumentStore)store).Options;
        if (options.Logger() is FailOneTaintRead already) return already;
        var logger = new FailOneTaintRead();
        options.Logger(logger);
        return logger;
    }

    public IMartenSessionLogger StartSession(IQuerySession session) => new Session(this);

    public void SchemaChange(string sql) { }

    private sealed class Session(FailOneTaintRead owner) : IMartenSessionLogger
    {
        public void LogSuccess(NpgsqlCommand command) { }
        public void LogFailure(NpgsqlCommand command, Exception ex) { }
        public void LogSuccess(NpgsqlBatch batch) { }
        public void LogFailure(NpgsqlBatch batch, Exception ex) { }
        public void LogFailure(Exception ex, string message) { }
        public void RecordSavedChanges(IDocumentSession session, IChangeSet commit) { }
        public void OnBeforeExecute(NpgsqlBatch batch) { }

        public void OnBeforeExecute(NpgsqlCommand command)
        {
            if (!command.CommandText.Contains("mt_doc_workspacetaint", StringComparison.Ordinal)) return;
            if (Interlocked.CompareExchange(ref owner._armed, 0, 1) == 1)
                throw new NpgsqlException("Test: exception while reading from stream", new TimeoutException("Test: timeout during reading attempt"));
        }
    }
}
