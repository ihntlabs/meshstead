using System.Text.Json;
using Marten;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Tools;

namespace Meshstead.Web.Tests;

/// <summary>
/// Helpers for the tests of the job tools (scheduling S1, Task 5): a call of one of them as the agent module sends it, and every job in
/// the store. The world is <see cref="SkillWorld"/>'s, with its agent given the job tools.
/// </summary>
public static class JobToolTestData
{
    /// <summary>Wednesday 20 November 2030, 15:00 UTC (10:00 in New York): five days before <see cref="JobTestData.MondayAt8NewYork"/>.</summary>
    public static readonly DateTimeOffset WednesdayBefore = new(2030, 11, 20, 15, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A call of <paramref name="tool"/> by the world's agent (or <paramref name="agent"/>) in <paramref name="room"/>, for
    /// <paramref name="speaker"/> alone (or <paramref name="audience"/>), started by <paramref name="initiatedBy"/> (null: the speaker's
    /// message), timed by the host's clock. <paramref name="args"/> is sent as it is when it is a string, else as its JSON.
    /// <paramref name="approved"/> sends it as approved once, for the speaker.
    /// </summary>
    public static ExecuteTool JobCall(this MeshsteadFixture f, SkillWorld w, string tool, object args, Guid room, Guid speaker,
        string callId = "c1", List<Initiator>? initiatedBy = null, bool readOutside = false, bool approved = false, Guid[]? audience = null,
        string agent = SkillWorld.Agent)
    {
        var turn = Guid.NewGuid();
        var wire = new TurnContextWire(w.Org, room, Guid.NewGuid(), speaker, [.. audience ?? [speaker]], agent, turn, initiatedBy);
        return new ExecuteTool(wire.Thread, turn, 1, new ToolCall(callId, tool, args as string ?? JsonSerializer.Serialize(args)), wire,
            f.Clock.GetUtcNow().AddMinutes(1), Approved: approved, ApprovedTarget: approved ? $"person:{speaker}" : null, ReadOutside: readOutside);
    }

    /// <summary>Every job in the store, by name.</summary>
    public static async Task<List<Job>> AllJobsAsync(this MeshsteadFixture f)
    {
        await using var q = f.Query();
        return [.. (await q.Query<Job>().ToListAsync()).OrderBy(j => j.Name, StringComparer.Ordinal)];
    }
}
