using System.Data.Common;
using JasperFx;

namespace Meshstead;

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
}
