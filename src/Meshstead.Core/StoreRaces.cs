using System.Data.Common;
using JasperFx;
using Npgsql;

namespace Meshstead;

/// <summary>Typed 409 conflict raised by Marten's <c>ExceptionTransforms</c> when a named unique index rejects a concurrent write.</summary>
public sealed class UniqueConstraintConflictException(string title, string logLabel, Exception innerException)
    : Exception(title, innerException)
{
    public string Title { get; } = title;
    public string LogLabel { get; } = logLabel;
}

/// <summary>What a store's version-checked write treats as "another write got there first", so it reads again and tries again.</summary>
public static class StoreRaces
{
    /// <summary>
    /// A write that lost to another: the document's version moved on (optimistic concurrency), or a unique index refused a
    /// second document of the same key (two of one name made at the same moment). Anywhere in the inner chain.
    /// </summary>
    public static bool IsLostRace(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            if (x is ConcurrencyException) return true;
            if (x is DbException { SqlState: "23505" }) return true;
            if (x is AggregateException agg && agg.InnerExceptions.Any(IsLostRace)) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a unique index named <paramref name="constraint"/> refused a write: a <see cref="PostgresException"/> with SQL state 23505 and
    /// that constraint name, anywhere in the inner chain (Marten wraps it). A unique violation on any other index is not.
    /// </summary>
    public static bool IsUniqueViolationOn(Exception e, string constraint)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            if (x is PostgresException { SqlState: "23505" } pg && pg.ConstraintName == constraint) return true;
            if (x is AggregateException agg && agg.InnerExceptions.Any(inner => IsUniqueViolationOn(inner, constraint))) return true;
        }
        return false;
    }
}
