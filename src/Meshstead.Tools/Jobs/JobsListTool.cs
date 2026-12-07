using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Marten;
using Meshstead.Jobs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>jobs_list</c> (scheduling design §3): the speaker's own jobs with this agent, in their private chat with it only, for them alone.
/// Each row holds everything an <c>update</c> sends back (its id, its version, its name, its <c>cron</c> or its <c>once</c> as a clock
/// reading in the job's zone, its instruction), with its schedule in words, its state, its next run and its last run.
/// </summary>
public sealed class JobsListTool : ITool
{
    private const string Description =
        "Lists the person's scheduled jobs with this agent: each one's id, version, name, schedule, instruction, check, state, next run and last run. "
        + "Only in their private chat with you.";

    private const string NoArgs = """{"type":"object","properties":{}}""";

    internal const string NoJobs = "There are no jobs with this agent yet.";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public ToolDefinition Definition { get; } = new(JobTools.List, Description, NoArgs, ToolEffect.Read, TimeSpan.FromSeconds(10), Group: ToolGroups.Jobs);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult(JobManageTool.PlaceRefusal(ctx) is { } refusal ? ApprovalNeed.Fails(refusal) : null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = JobManageTool.SpeakerOnly(ctx);
        if (JobManageTool.PlaceRefusal(ctx) is { } refusal) return ToolResult.Fail(refusal, visibility);

        await using var query = services.GetRequiredService<IDocumentStore>().QuerySession();
        var jobs = (await JobStore.MineAsync(query, ctx.Speaker.Value, ctx.Org.Value, ct)).Where(j => j.Agent == ctx.Agent.Value).ToList();
        var targetIds = jobs.Select(j => j.TargetRoomId).OfType<Guid>().Distinct().ToArray();
        var roomNames = targetIds.Length > 0
            ? (await query.LoadManyAsync<Room>(ct, targetIds)).ToDictionary(r => r.Id, r => r.Name)
            : new Dictionary<Guid, string>();
        return ToolResult.Ok(jobs.Count == 0 ? NoJobs : JsonSerializer.Serialize(jobs.Select(j => Row(j, roomNames)), Json), visibility);
    }

    private static object Row(Job j, IReadOnlyDictionary<Guid, string> roomNames) => new
    {
        id = j.Id.ToString(),
        version = j.Version.ToString(),
        name = j.Name,
        cron = j.Schedule.Cron,
        once = j.Schedule.Once is { } at ? JobCard.Local(at, j.TimeZone).ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture) : null,
        instruction = j.Instruction,
        target_room_id = j.TargetRoomId?.ToString(),
        target_room_name = j.TargetRoomId is { } tid && roomNames.TryGetValue(tid, out var rname) ? rname : null,
        deny_and_carry_on = j.DenyAndCarryOn,
        secrets = j.Secrets,
        // The check as it is stored, script and all: an update sends it back whole (Task 8b).
        check = j.Check is { } c ? new { fetch = c.Fetch, script = c.Script } : null,
        arrival = j.Arrival is { } a ? new { source = a.Source.ToString().ToLowerInvariant(), mode = a.Mode.ToString().ToLowerInvariant(), account_id = a.AccountId } : null,
        schedule = JobTimes.Describe(j),
        state = j.State.ToString().ToLowerInvariant(),
        // Only an on job has a next run: a paused one runs again from when it is resumed, and a done one never.
        next_run = j.State == JobState.On && j.NextRunAt is { } next ? JobCard.When(next, j.TimeZone) : null,
        last_run = j.Last is { } last ? new { at = JobCard.When(last.RanAt, j.TimeZone), outcome = last.Outcome } : null,
    };
}
