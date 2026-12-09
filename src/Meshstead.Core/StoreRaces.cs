using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using JasperFx;
using JasperFx.Core.Exceptions;
using Npgsql;

namespace Meshstead;

/// <summary>Typed 409 conflict raised by Marten's <c>ExceptionTransforms</c> when a named unique index rejects a concurrent write.</summary>
public sealed class UniqueConstraintConflictException(string title, string logLabel, Exception innerException)
    : Exception(title, innerException)
{
    public string Title { get; } = title;
    public string LogLabel { get; } = logLabel;
}

/// <summary>Transforms wrapped PostgreSQL unique-constraint violations (23505) into typed <see cref="UniqueConstraintConflictException"/>s.</summary>
public sealed class UniqueConstraintConflictTransform(
    IReadOnlyDictionary<string, (string Title, string LogLabel)> conflicts)
    : IExceptionTransform
{
    public bool TryTransform(Exception original, [NotNullWhen(true)] out Exception? transformed)
    {
        if (StoreRaces.FindPostgresUniqueViolation(original) is { ConstraintName: { } constraint }
            && conflicts.TryGetValue(constraint, out var info))
        {
            transformed = new UniqueConstraintConflictException(info.Title, info.LogLabel, original);
            return true;
        }

        transformed = null;
        return false;
    }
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
    /// Finds the first <see cref="PostgresException"/> with SQL state 23505 anywhere in <paramref name="e"/>'s
    /// <see cref="Exception.InnerException"/> chain or <see cref="AggregateException.InnerExceptions"/>.
    /// </summary>
    public static PostgresException? FindPostgresUniqueViolation(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            if (x is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
                return pg;
            if (x is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    if (FindPostgresUniqueViolation(inner) is { } found)
                        return found;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Whether a unique index named <paramref name="constraint"/> refused a write: a <see cref="PostgresException"/> with SQL state 23505 and
    /// that constraint name, anywhere in the inner chain (Marten wraps it). A unique violation on any other index is not.
    /// </summary>
    public static bool IsUniqueViolationOn(Exception e, string constraint) =>
        FindPostgresUniqueViolation(e)?.ConstraintName == constraint;
}
