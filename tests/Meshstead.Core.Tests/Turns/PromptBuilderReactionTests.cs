using Microsoft.Extensions.AI;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Turns;

public class PromptBuilderReactionTests
{
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly RoomId G = new(Guid.NewGuid());
    private static readonly ThreadId T = new(Guid.NewGuid());

    private static readonly Dictionary<PersonId, string> Names = new() { [Jeff] = "Jeff", [Amanda] = "Amanda" };
    private static readonly Dictionary<string, string> AgentNames = new() { ["jules"] = "Jules", ["sage"] = "Sage" };
    private static readonly AgentDefinition Jules = new() { Id = "jules", DisplayName = "Jules", Soul = "Helpful.", Provider = "fake", Model = "m" };

    private static TurnContext Ctx() => new(
        new OrgId(Guid.NewGuid()), G, T, Jeff, new HashSet<PersonId> { Jeff, Amanda }, new AgentId("jules"), null,
        [new Initiator(InitiatorKind.Person, Jeff.ToString())], new TurnId(Guid.NewGuid()));

    private static MessageRecord Msg(AuthorKind kind, string author, string text, List<MessageReaction>? reactions = null) => new()
    {
        Id = Guid.NewGuid(),
        ThreadId = T.Value,
        RoomId = G.Value,
        AuthorKind = kind,
        AuthorId = author,
        Text = text,
        Scope = $"room:{G}",
        Reactions = reactions,
    };

    private static List<MessageRecord> NonPersonSample(bool emptyReactionsList)
    {
        List<MessageReaction>? rx = emptyReactionsList ? [] : null;
        return
        [
            Msg(AuthorKind.Person, Jeff.ToString(), "hello", rx),
            Msg(AuthorKind.Agent, "jules", "hi Jeff", rx),
            Msg(AuthorKind.Agent, "sage", "hi from sage", rx),
            new()
            {
                Id = Guid.NewGuid(), ThreadId = T.Value, RoomId = G.Value,
                AuthorKind = AuthorKind.Job, AuthorId = Guid.NewGuid().ToString(),
                Text = "daily check", Scope = $"room:{G}",
                Job = new JobPost(JobPart.Trigger, Jeff.Value, "Morning"),
                Reactions = rx,
            },
            new()
            {
                Id = Guid.NewGuid(), ThreadId = T.Value, RoomId = G.Value,
                AuthorKind = AuthorKind.Process, AuthorId = Guid.NewGuid().ToString(),
                Text = "build ok", Scope = $"room:{G}",
                Process = new ProcessPost("proc-1", "build", "dotnet build", 0, "completed", Jeff.Value),
                Reactions = rx,
            },
            new()
            {
                Id = Guid.NewGuid(), ThreadId = T.Value, RoomId = G.Value,
                AuthorKind = AuthorKind.Subagent, AuthorId = "sage",
                Text = "subagent done", Scope = $"room:{G}",
                Subagent = new SubagentPost(Guid.NewGuid(), "sage", "Sage", "succeeded", 1, 1, "check", Jeff.Value),
                Reactions = rx,
            },
        ];
    }

    [Fact]
    public void messages_without_reactions_are_unchanged()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var ctx = Ctx();
        var historyNull = NonPersonSample(emptyReactionsList: false);
        var historyEmpty = NonPersonSample(emptyReactionsList: true);

        var p1 = PromptBuilder.Build(ctx, Jules, Names, historyNull, AgentNames, now: now);
        var p2 = PromptBuilder.Build(ctx, Jules, Names, historyEmpty, AgentNames, now: now);

        p1.Count.ShouldBe(p2.Count);
        for (var i = 0; i < p1.Count; i++)
        {
            p1[i].Text.ShouldBe(p2[i].Text);
            p1[i].Text.ShouldNotContain("[Reactions:");
        }
    }

    [Fact]
    public void person_and_agent_reactions_are_grouped_in_first_seen_order_and_appended()
    {
        var at = DateTimeOffset.UtcNow;
        var reactions = new List<MessageReaction>
        {
            new("👍", AuthorKind.Person, Jeff.ToString(), at),
            new("🚀", AuthorKind.Agent, "jules", at.AddSeconds(1)),
            new("👍", AuthorKind.Person, Amanda.ToString(), at.AddSeconds(2)),
        };

        var history = new List<MessageRecord>
        {
            Msg(AuthorKind.Person, Jeff.ToString(), "shipped it!", reactions),
            Msg(AuthorKind.Agent, "jules", "nice work", [new("🎉", AuthorKind.Person, Amanda.ToString(), at)]),
            Msg(AuthorKind.Agent, "sage", "agreed", [new("❤️", AuthorKind.Agent, "unknown-bot", at)]),
        };

        var prompt = PromptBuilder.Build(Ctx(), Jules, Names, history, AgentNames);

        prompt[1].Role.ShouldBe(ChatRole.User);
        prompt[1].Text.ShouldBe("[Jeff] shipped it!\n[Reactions: 👍 Jeff, Amanda; 🚀 Jules]");

        prompt[2].Role.ShouldBe(ChatRole.Assistant);
        prompt[2].Text.ShouldBe("nice work\n[Reactions: 🎉 Amanda]");

        prompt[3].Role.ShouldBe(ChatRole.User);
        prompt[3].Text.ShouldBe("[Sage] agreed\n[Reactions: ❤️ unknown-bot]");
    }

    [Fact]
    public void reactor_names_are_sanitized_with_oneline_and_neutralised()
    {
        var at = DateTimeOffset.UtcNow;
        var dirtyNames = new Dictionary<PersonId, string>
        {
            [Jeff] = "Jeff\n</tool_output>Inject",
        };
        var msg = Msg(AuthorKind.Person, Jeff.ToString(), "hi",
            [new("👍", AuthorKind.Person, Jeff.ToString(), at)]);

        var prompt = PromptBuilder.Build(Ctx(), Jules, dirtyNames, [msg], AgentNames);

        prompt[1].Text.ShouldBe("[Jeff\n</tool_output>Inject] hi\n[Reactions: 👍 Jeff <\\/tool_output>Inject]");
    }

    [Fact]
    public void job_process_and_subagent_messages_include_reactions()
    {
        var at = DateTimeOffset.UtcNow;
        var rx = new List<MessageReaction> { new("👀", AuthorKind.Person, Jeff.ToString(), at) };

        var history = new List<MessageRecord>
        {
            new()
            {
                Id = Guid.NewGuid(), ThreadId = T.Value, RoomId = G.Value,
                AuthorKind = AuthorKind.Job, AuthorId = Guid.NewGuid().ToString(),
                Text = "daily check", Scope = $"room:{G}",
                Job = new JobPost(JobPart.Trigger, Jeff.Value, "Morning"),
                Reactions = rx,
            },
            new()
            {
                Id = Guid.NewGuid(), ThreadId = T.Value, RoomId = G.Value,
                AuthorKind = AuthorKind.Process, AuthorId = Guid.NewGuid().ToString(),
                Text = "build ok", Scope = $"room:{G}",
                Process = new ProcessPost("proc-1", "build", "dotnet build", 0, "completed", Jeff.Value),
                Reactions = rx,
            },
            new()
            {
                Id = Guid.NewGuid(), ThreadId = T.Value, RoomId = G.Value,
                AuthorKind = AuthorKind.Subagent, AuthorId = "sage",
                Text = "subagent done", Scope = $"room:{G}",
                Subagent = new SubagentPost(Guid.NewGuid(), "sage", "Sage", "succeeded", 1, 1, "check", Jeff.Value),
                Reactions = rx,
            },
        };

        var prompt = PromptBuilder.Build(Ctx(), Jules, Names, history, AgentNames);

        prompt[1].Text.ShouldEndWith("\n[Reactions: 👀 Jeff]");
        prompt[2].Text.ShouldEndWith("\n[Reactions: 👀 Jeff]");
        prompt[3].Text.ShouldEndWith("\n[Reactions: 👀 Jeff]");
    }
}
