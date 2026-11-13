using Marten;
using Marten.Services;
using System.Text.RegularExpressions;
using Npgsql;

namespace Meshstead.Web.Tests;

/// <summary>
/// Set as a session's <c>Logger</c>: counts the database round trips the session makes and keeps the text of every command
/// (each command of a batch too), so a test can say which tables a read touched.
/// </summary>
public sealed class QueryCounter : IMartenSessionLogger
{
    private readonly List<string> _texts = [];
    private readonly List<object?> _values = [];

    public int Commands { get; private set; }

    /// <summary>The text of every command run, in order.</summary>
    public IReadOnlyList<string> Texts => _texts;

    /// <summary>
    /// Whether some command run names <paramref name="table"/> (for example <c>mt_doc_room</c>, which is not
    /// <c>mt_doc_roomdeletion</c>): the whole name, as an identifier.
    /// </summary>
    public bool Touched(string table)
    {
        var name = new Regex($"(?<![A-Za-z0-9_]){Regex.Escape(table)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase);
        return _texts.Any(name.IsMatch);
    }

    /// <summary>
    /// Whether some command run was handed <paramref name="value"/> as a parameter: a row looked up by that id (a table
    /// name cannot say which of the rows of one table was read). A value inside an array or list parameter (a batch load by
    /// ids) counts too.
    /// </summary>
    public bool Bound(object value) => _values.Any(v => Equals(v, value));

    /// <summary>How many commands run name <paramref name="table"/> (as <see cref="Touched"/> does).</summary>
    public int CommandsTouching(string table)
    {
        var name = new Regex($"(?<![A-Za-z0-9_]){Regex.Escape(table)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase);
        return _texts.Count(name.IsMatch);
    }

    public void LogSuccess(NpgsqlCommand command) => Record(command);
    public void LogFailure(NpgsqlCommand command, Exception ex) => Record(command);
    public void LogSuccess(NpgsqlBatch batch) => Record(batch);
    public void LogFailure(NpgsqlBatch batch, Exception ex) => Record(batch);
    public void LogFailure(Exception ex, string message) { }
    public void RecordSavedChanges(IDocumentSession session, IChangeSet commit) { }
    public void OnBeforeExecute(NpgsqlCommand command) { }
    public void OnBeforeExecute(NpgsqlBatch batch) { }

    private void Record(NpgsqlCommand command)
    {
        Commands++;
        _texts.Add(command.CommandText);
        AddValues(command.Parameters);
    }

    private void Record(NpgsqlBatch batch)
    {
        Commands++;
        foreach (var command in batch.BatchCommands)
        {
            _texts.Add(command.CommandText);
            AddValues(command.Parameters);
        }
    }

    private void AddValues(System.Data.Common.DbParameterCollection parameters)
    {
        foreach (System.Data.Common.DbParameter p in parameters)
        {
            _values.Add(p.Value);
            if (p.Value is System.Collections.IEnumerable items and not string)
                foreach (var item in items) _values.Add(item);
        }
    }
}
