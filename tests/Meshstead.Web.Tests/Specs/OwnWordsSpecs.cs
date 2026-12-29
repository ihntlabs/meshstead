using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Skills;
using Meshstead.Tools;
using static Meshstead.Web.Tests.JobToolTestData;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// Friction slice 2 (owner ruling 2026-11-18): only the owner's own words, in their private chat, change a plain job with no card, or keep
/// a skill after outside content with no card. "The owner's own words" is <see cref="JobTools.InPrivateChatBySpeaker"/>: the speaker's own
/// message (the turn's one initiator), in the speaker's private room with this agent, heard by them alone. Every other turn keeps the card
/// it had: a turn whose initiator is not the speaker (every shape of that is <c>JobToolsTests</c>' Core theory on
/// <see cref="Initiators.BySpeaker"/>), a job's run, a shared room (where a listening turn is), and a private room someone else hears; and so
/// does a job with a check, a change that adds one, and anything after outside content. A delete in the owner's own words asks nothing for
/// any job. The rows that other tests already prove (a job's run and a heard private room for jobs, a shared room others hear for skills:
/// <c>JobToolTests</c>, <c>SkillToolTests</c>, <c>SkillSaveCardTests</c>) are not repeated here.
/// Each call is sent as the agent module sends it, through the real tool handler and the real store; member A of
/// <see cref="SkillWorld"/> is the speaker and the job's owner, and the clock is <see cref="WednesdayBefore"/>.
/// </summary>
[BobcatFeature("What the owner's own words change with no card")]
public class OwnWordsSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private const string Check = "http://shop.example/price";
    private const string NoticeEnd = "You can pause or delete it on the Jobs page.\"";
    private const string WrongPlace = "Jobs can only be set up, changed or listed in a private chat with this agent. Ask there.";

    private SkillWorld _w = null!;
    private ExecuteTool _call = null!;
    private Job? _job;

    // ---------------------------------------------------------------- A new job

    /// <summary>
    /// A plain job (no check) asked for in the owner's own words, in a chat that has read nothing from outside, is set up at once, and the
    /// answer carries the line the agent passes on. Every other turn is asked on a card or refused, and nothing is stored until a person
    /// says yes.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | turn                                                  | job          | answers          |
        | the owner's own message in their private chat         | plain        | set up at once   |
        | the owner's own message in their private chat         | with a check | a card           |
        | a turn whose initiator is not the speaker             | plain        | a plain job card |
        | the owner's message in a shared room they alone hear  | plain        | the wrong place  |
        """)]
    public async Task only_the_owners_own_words_set_up_a_plain_job_with_no_card(string turn, string job, string answers)
    {
        // Given an agent with the job tools
        await AnAgentWithTheJobTools();
        // And a create of a job, sent for {turn}
        await ACallFor(turn, Create(job));

        // When the call reaches the tools
        await WhenReceived(_call);

        // Then it answers {answers}
        await TheJobCallAnswers(answers, created: true);
    }

    // ---------------------------------------------------------------- A job there is

    /// <summary>
    /// A change of one of the owner's jobs in their own words: a plain job is changed, resumed or deleted at once; a job with a check, before
    /// or after the change, waits on its card, so a change that adds a check (the one way an update widens what a job can do) and a change of
    /// a job with a script are never stored without the owner reading them. A delete only narrows, so it asks nothing, check or not.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | job          | change                 | answers        |
        | plain        | update                 | set up at once |
        | plain        | resume                 | set up at once |
        | plain        | delete                 | set up at once |
        | plain        | update adding a check  | a card         |
        | with a check | update                 | a card         |
        | with a check | update dropping it     | a card         |
        | with a check | resume                 | a card         |
        | with a check | delete                 | set up at once |
        """)]
    public async Task a_change_to_a_job_with_a_check_or_one_that_adds_a_check_waits_on_its_card_and_a_delete_never_does(string job, string change, string answers)
    {
        // Given an agent with the job tools
        await AnAgentWithTheJobTools();
        // And the owner's job, {job}, paused for a resume
        await TheOwnersJob(job, paused: change == "resume");
        // And its {change}, in the owner's own words in their private chat
        await ACallFor("the owner's own message in their private chat", Change(change));

        // When the call reaches the tools
        await WhenReceived(_call);

        // Then it answers {answers}
        await TheJobCallAnswers(answers, created: false);
    }

    // ---------------------------------------------------------------- Steps

    [Given("an agent with the job tools")]
    public async Task AnAgentWithTheJobTools()
    {
        _w = await F.SkillWorldAsync(provider: "fake", tools: [JobTools.Manage, JobTools.List]);
        F.ClockAt(WednesdayBefore);
    }

    [Given("an agent with the skill tools, and a skill of the owner's private chat")]
    public async Task AnAgentWithTheSkillTools()
    {
        _w = await F.SkillWorldAsync(provider: "fake", tools: ["web_fetch", SkillTools.View, SkillTools.Manage]);
        await F.SeedSkillAsync(_w.Org, SkillWorld.Agent, ReachOf(_w.PrivateA), "tidy-up", "1. Tidy.");
    }

    [Given("the owner's job, {job}")]
    public async Task TheOwnersJob(string job, bool paused)
    {
        _job = JobTestData.Weekly(_w);
        _job.Check = job switch
        {
            "plain" => null,
            "with a check" => new JobCheck([Check], "cat input/1.txt"),
            _ => throw new ArgumentOutOfRangeException(nameof(job), job, null),
        };
        if (paused) _job.State = JobState.Paused;
        await F.InsertJobsAsync(_job);
        _job = await F.JobAsync(_job.Id);
    }

    /// <summary>The call, sent for <paramref name="turn"/>: who started it, where, and heard by whom.</summary>
    [Given("a job call, sent for {turn}")]
    public async Task ACallFor(string turn, object args)
    {
        var (room, audience, initiatedBy) = Turn(turn);
        _call = F.JobCall(_w, JobTools.Manage, args, room, _w.MemberA, initiatedBy: initiatedBy, audience: audience);
        await F.EnsureThreadAsync(_call.ThreadId);
    }

    /// <summary>
    /// What the job call answered, and what the store holds after it: set up at once (succeeded, with the notice, and the change stored), a
    /// card for the owner alone that offers neither the reply nor always (and nothing changed), or a refusal (and nothing changed).
    /// </summary>
    [Then("the job call answers {answers}")]
    public async Task TheJobCallAnswers(string answers, bool created)
    {
        var replies = Replies().ToList();
        var jobs = await JobsAsync();
        string[] untouched = created ? [] : [$"{_job!.Name} {_job.State} {_job.Version}"];
        switch (answers)
        {
            case "set up at once":
                // A delete says only that the job is deleted: there is nothing left to pause.
                var deleted = _call.Call.ArgumentsJson.Contains("\"action\":\"delete\"", StringComparison.Ordinal);
                ThenExactly("answers", replies.Select(r => r is ToolExecuted e
                        ? $"{e.Outcome}, ends with the notice: {e.Content.EndsWith(NoticeEnd, StringComparison.Ordinal)}"
                        : "a card"),
                    $"{ToolOutcome.Succeeded}, ends with the notice: {!deleted}");
                Claim(created ? jobs.Count == 1 : !jobs.SequenceEqual(untouched), $"the job was stored as asked: {string.Join("; ", jobs)}");
                break;
            case "a card":
            case "a plain job card":
                var expectedTurnKey = answers == "a plain job card" ? "job:plain" : "none";
                ThenExactly("answers", replies.Select(r => r is ToolApprovalNeeded a ? $"a card for {(a.Target == $"person:{_w.MemberA}" ? "the owner" : a.Target)}, turn key {a.TurnKey ?? "none"}, standing key {a.StandingKey ?? "none"}" : $"{((ToolExecuted)r).Outcome}: {((ToolExecuted)r).Content}"),
                    $"a card for the owner, turn key {expectedTurnKey}, standing key none");
                ThenExactly("jobs", jobs, untouched);
                break;
            case "the wrong place":
                ThenExactly("answers", replies.Select(r => r is ToolExecuted e ? $"{e.Outcome}: {e.Content}" : "a card"),
                    $"{ToolOutcome.Failed}: {WrongPlace}");
                ThenExactly("jobs", jobs, untouched);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(answers), answers, null);
        }
    }

    // ---------------------------------------------------------------- Mechanics

    /// <summary>
    /// Each turn as the agent module would send it: the room, the audience, and who started it (null: the speaker's own message).
    /// </summary>
    private (Guid Room, Guid[] Audience, List<Initiator>? InitiatedBy) Turn(string turn)
    {
        var owner = new PersonId(_w.MemberA);
        return turn switch
        {
            "the owner's own message in their private chat" => (_w.PrivateA, [_w.MemberA], [Initiators.Person(owner)]),
            // Production never builds this shape (the speaker is the trigger's author); it stands for every turn that is not the
            // speaker's own message, whose shapes the Core theory on Initiators.BySpeaker lists.
            "a turn whose initiator is not the speaker" =>
                (_w.PrivateA, [_w.MemberA], [Initiators.Person(new PersonId(_w.MemberB))]),
            "a job's run in the owner's private chat" => (_w.PrivateA, [_w.MemberA], [Initiators.Job(Guid.NewGuid())]),
            "the owner's message in a shared room they alone hear" => (_w.Shared, [_w.MemberA], null),
            "the owner's message in their private room heard by another" => (_w.PrivateA, [_w.MemberA, _w.Admin], null),
            _ => throw new ArgumentOutOfRangeException(nameof(turn), turn, null),
        };
    }

    private static object Create(string job) => job switch
    {
        "plain" => new { action = "create", name = "Weekly summary", cron = "0 8 * * 1", instruction = "Summarise the week." },
        "with a check" => new
        {
            action = "create", name = "Weekly summary", cron = "0 8 * * 1", instruction = "Summarise the week.",
            check = new { fetch = new[] { Check }, script = "cat input/1.txt" },
        },
        _ => throw new ArgumentOutOfRangeException(nameof(job), job, null),
    };

    /// <summary>The change of <see cref="_job"/>: an update sends the whole job, renamed, with its check as the row says.</summary>
    private object Change(string change)
    {
        var (id, version) = (_job!.Id, _job.Version.ToString());
        object? check = _job.Check is { } c ? new { fetch = c.Fetch, script = c.Script } : null;
        object Update(object? withCheck) => new
        {
            action = "update", id, version, name = "Weekly report", cron = "0 8 * * 1", instruction = "Summarise the week.", check = withCheck,
        };
        return change switch
        {
            "update" => Update(check),
            "update adding a check" => Update(new { fetch = new[] { Check }, script = "cat input/1.txt" }),
            "update dropping it" => Update(null),
            "resume" => new { action = "resume", id, version },
            "delete" => new { action = "delete", id, version },
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };
    }

    /// <summary>The answers the last act cascaded: a tool's result or a card.</summary>
    private IEnumerable<object> Replies() =>
        LastAct.Session!.Sent.AllMessages().Concat(LastAct.Session.NoRoutes.AllMessages()).Where(m => m is ToolExecuted or ToolApprovalNeeded).Distinct();

    /// <summary>Every job in the store, as "name state version".</summary>
    private async Task<List<string>> JobsAsync()
    {
        await using var q = F.Query();
        return [.. (await q.Query<Job>().ToListAsync()).Select(j => $"{j.Name} {j.State} {j.Version}")];
    }
}
