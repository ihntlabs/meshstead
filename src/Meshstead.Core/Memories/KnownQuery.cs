namespace Meshstead.Memories;

/// <summary>
/// One page of what agents know, for Settings: an optional search (English words, or text it contains), an agent, a place
/// (<c>private</c> or <c>room:{id}</c>), the cursor (newest first: rows older than <see cref="BeforeAt"/>, or as old with a smaller id)
/// and how many to return.
/// </summary>
public sealed record KnownQuery(string? Q, string? Agent, string? From, DateTimeOffset? BeforeAt, Guid? BeforeId, int Take)
{
    /// <summary>
    /// A time as Postgres keeps it: to the microsecond, rounded half to even. Cursors and the merge use it, so a page boundary inside
    /// one learning batch (several facts within a microsecond) neither skips nor repeats one.
    /// </summary>
    public static DateTimeOffset Micro(DateTimeOffset at) =>
        new(at.UtcTicks - at.UtcTicks % 10 + (long)Math.Round(at.UtcTicks % 10 / 10.0, MidpointRounding.ToEven) * 10, TimeSpan.Zero);

    /// <summary>The query after <paramref name="lastAt"/>/<paramref name="lastId"/>: the next batch, by position, not by count.</summary>
    public KnownQuery After(DateTimeOffset lastAt, Guid lastId) => this with { BeforeAt = lastAt, BeforeId = lastId };

    /// <summary>The SQL filters and their values shared by both stores: agent, search and cursor (the place is each store's own).</summary>
    internal (string Sql, List<object> Args) Filters()
    {
        var sql = new System.Text.StringBuilder();
        var args = new List<object>();
        if (!string.IsNullOrWhiteSpace(Agent))
        {
            sql.Append(" and data->>'Agent' = ?");
            args.Add(Agent);
        }
        // A NUL cannot reach Postgres as text.
        var q = Q?.Replace("\0", "", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(q))
        {
            // websearch_to_tsquery never fails on syntax; the contains match finds what stemming does not.
            sql.Append(" and (to_tsvector('english', data->>'Text') @@ websearch_to_tsquery('english', ?) or data->>'Text' ilike ? escape '!')");
            args.Add(q);
            args.Add("%" + q.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%");
        }
        if (BeforeAt is { } at && BeforeId is { } id)
        {
            sql.Append(" and ((data->>'At')::timestamptz < ? or ((data->>'At')::timestamptz = ? and id < ?))");
            args.Add(Micro(at));
            args.Add(Micro(at));
            args.Add(id);
        }
        return (sql.ToString(), args);
    }
}
