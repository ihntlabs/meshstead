using Meshstead.Jobs;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Jobs;

/// <summary>
/// What a job's turn is offered, and when its reply says it has nothing to say. Both are decided by whether a job set the turn
/// going (<see cref="Initiators.ByJob"/>), never by whether its id reads as one.
/// </summary>
public class JobToolsTests
{
    private static ToolDefinition Tool(string name) => new(name, "", "{}", ToolEffect.Read, TimeSpan.FromSeconds(1));

    private static readonly IReadOnlyList<ToolDefinition> AgentTools =
        [Tool("echo_tool"), Tool("job_manage"), Tool("skill_manage"), Tool("skill_view"), Tool("jobs_list")];

    private static List<string> Offered(params Initiator[] initiatedBy) => [.. JobTools.OfferedTo(AgentTools, initiatedBy).Select(t => t.Name)];

    [Fact]
    public void a_job_turn_is_offered_neither_job_nor_skill_management()
    {
        Offered(new Initiator(InitiatorKind.Job, Guid.NewGuid().ToString())).ShouldBe(["echo_tool", "skill_view", "jobs_list"]);
        // Control: a person's turn is offered every tool the agent has.
        Offered(new Initiator(InitiatorKind.Person, Guid.NewGuid().ToString()))
            .ShouldBe(["echo_tool", "job_manage", "skill_manage", "skill_view", "jobs_list"]);
    }

    [Theory]
    [InlineData("not-a-job-id")]
    [InlineData("")]
    public void a_malformed_job_initiator_is_still_a_job(string id)
    {
        Initiators.ByJob([new Initiator(InitiatorKind.Job, id)]).ShouldBeTrue();
        Initiators.JobOf([new Initiator(InitiatorKind.Job, id)]).ShouldBeNull("JobOf finds no job in it, which is why it never decides this");
        Offered(new Initiator(InitiatorKind.Job, id)).ShouldBe(["echo_tool", "skill_view", "jobs_list"]);
        // A job anywhere in the list counts, as JobOf would find it.
        Offered(new Initiator(InitiatorKind.Person, Guid.NewGuid().ToString()), new Initiator(InitiatorKind.Job, id))
            .ShouldBe(["echo_tool", "skill_view", "jobs_list"]);
    }

    [Fact]
    public void no_initiator_is_not_a_job()
    {
        Initiators.ByJob(null).ShouldBeFalse();
        Initiators.ByJob([]).ShouldBeFalse();
        Initiators.ByJob([new Initiator(InitiatorKind.Agent, "sage")]).ShouldBeFalse();
    }

    /// <summary>
    /// "The owner's own words" (friction slice 2): the turn's one initiator is its speaker. Every other shape (another person, an agent, a
    /// job, the speaker beside anyone else, none at all) is not, so it never changes a plain job or keeps a skill with no card.
    /// </summary>
    [Theory]
    [InlineData("the speaker alone", true)]
    [InlineData("another person", false)]
    [InlineData("an agent", false)]
    [InlineData("a job", false)]
    [InlineData("the speaker and another person", false)]
    [InlineData("another person and the speaker", false)]
    [InlineData("the speaker and a job", false)]
    [InlineData("nobody", false)]
    [InlineData("no list", false)]
    public void only_a_turn_whose_one_initiator_is_its_speaker_is_by_the_speaker(string initiatedBy, bool bySpeaker)
    {
        var speaker = new PersonId(Guid.NewGuid());
        var other = Initiators.Person(new PersonId(Guid.NewGuid()));
        var self = Initiators.Person(speaker);
        IReadOnlyList<Initiator>? list = initiatedBy switch
        {
            "the speaker alone" => [self],
            "another person" => [other],
            "an agent" => [new Initiator(InitiatorKind.Agent, "sage")],
            "a job" => [Initiators.Job(Guid.NewGuid())],
            "the speaker and another person" => [self, other],
            "another person and the speaker" => [other, self],
            "the speaker and a job" => [self, Initiators.Job(Guid.NewGuid())],
            "nobody" => [],
            "no list" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(initiatedBy)),
        };
        Initiators.BySpeaker(list, speaker).ShouldBe(bySpeaker);
    }

    [Theory]
    [InlineData("[SILENT]", true)]
    [InlineData("[SILENT]\n", true)]
    [InlineData("  [SILENT] \r\n", true)]
    [InlineData("[SILENT] x", false)]
    [InlineData("ok [SILENT]", false)]
    [InlineData("[silent]", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void only_a_reply_that_is_exactly_silent_once_trimmed_is_silent(string? reply, bool silent) =>
        JobTools.IsSilent(reply).ShouldBe(silent);
}
