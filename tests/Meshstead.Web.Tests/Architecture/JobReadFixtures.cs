using Marten;
using Meshstead.Rooms;
using Meshstead.Scheduling;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Tests.Architecture;

/// <summary>
/// Violations written on purpose, never run: <see cref="ReadPathTests"/> points its scans at this type to prove that they would
/// report a read of a <see cref="Job"/> from outside <see cref="Jobs"/>, and a Wolverine load of one. A scan that finds these
/// is a scan whose empty answer for the product code means something.
/// </summary>
internal static class JobReadViolation
{
    public static Task<IReadOnlyList<Job>> Queries(IQuerySession session) => session.Query<Job>().ToListAsync();
    public static Task<Job?> LoadsById(IQuerySession session, Guid id) => session.LoadAsync<Job>(id);

    // Controls: another document's read is no business of the rule for jobs.
    public static Task<IReadOnlyList<Room>> QueriesARoom(IQuerySession session) => session.Query<Room>().ToListAsync();

    public static void LoadedByEntity([Entity] Job job) { }

    // Controls: a parameter without an attribute, the house template's [NotBody], and another document loaded the same way.
    public static void PlainParameter(Job job) { }
    public static void SuppliedByALoad([NotBody] Job job) { }
    public static void RoomLoadedByEntity([Entity] Room room) { }
}
