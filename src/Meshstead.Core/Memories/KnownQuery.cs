namespace Meshstead.Memories;

/// <summary>
/// One page of what agents know, for Settings: an optional search (English words, or text it contains), an agent, a place
/// (<c>private</c> or <c>room:{id}</c>), the cursor (newest first: rows older than <see cref="BeforeAt"/>, or as old with a smaller id)
/// and how many to return.
/// </summary>
public sealed record KnownQuery(string? Q, string? Agent, string? From, DateTimeOffset? BeforeAt, Guid? BeforeId, int Take)
{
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
        if (!string.IsNullOrWhiteSpace(Q))
        {
            // websearch_to_tsquery never fails on syntax; the contains match finds what stemming does not.
            sql.Append(" and (to_tsvector('english', data->>'Text') @@ websearch_to_tsquery('english', ?) or data->>'Text' ilike ? escape '!')");
            args.Add(Q);
            args.Add("%" + Q.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%");
        }
        if (BeforeAt is { } at && BeforeId is { } id)
        {
            sql.Append(" and ((data->>'At')::timestamptz < ? or ((data->>'At')::timestamptz = ? and id < ?))");
            args.Add(at);
            args.Add(at);
            args.Add(id);
        }
        return (sql.ToString(), args);
    }
}
