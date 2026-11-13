using Marten;
using Marten.Services;
using System.Text.RegularExpressions;
using Npgsql;

namespace Meshstead.Web.Tests;

/// <summary>
/// Set as a session's <c>Logger</c>: counts the database round trips the session makes and keeps the text of every statement
/// (each statement of a batch too), so a test can say which tables a read touched. Two units, then: <see cref="Commands"/>
/// counts round trips (a batch is one), <see cref="StatementsTouching"/> counts statements (a batch can be several).
/// </summary>
public sealed class QueryCounter : IMartenSessionLogger
{
    private readonly List<string> _texts = [];
    private readonly List<object?> _values = [];

    /// <summary>The round trips made: one per command, and one per batch however many statements it holds.</summary>
    public int Commands { get; private set; }

    /// <summary>The text of every statement run, in order: each statement of a batch has its own entry.</summary>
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
    /// Whether some statement run was handed <paramref name="value"/> as a parameter: a row looked up by that id (a table
    /// name cannot say which of the rows of one table was read). A value inside an array or list parameter (a batch load by
    /// ids) counts too, and so does a string parameter that is the value's text (an id bound as text, as a <c>-&gt;&gt;</c>
    /// comparison or hand-written SQL binds it).
    /// </summary>
    public bool Bound(object value)
    {
        var text = value.ToString();
        return _values.Any(v => Equals(v, value) || (v is string s && s == text));
    }

    /// <summary>
    /// How many statements run name <paramref name="table"/> (as <see cref="Touched"/> does). A unit of its own: a batch of
    /// three statements is one of <see cref="Commands"/> and can be three here.
    /// </summary>
    public int StatementsTouching(string table)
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
