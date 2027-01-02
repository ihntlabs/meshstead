using JasperFx;
using JasperFx.Events;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Jobs;

/// <summary>
/// Runs a claimed run, decided on arrival (scheduling design §4 step 2; A-frame, skill wolverine-handlers-a-frame-architecture,
/// "Compound handler with validation"). Load stops, with nothing written and no lock taken, when the job or its org is gone, the job is
/// not on, the run is not the job's current one (a stale message), and when the run has already posted its trigger (a redelivery: the
/// trigger and its turn were committed with the run's turn id). While the org's jobs are paused it reads nothing more, and the run
/// gives the job back (<see cref="JobRuns.Start"/>). Otherwise it reads the owner, the agent and the owner's private room with the
/// agent, and locks the room's open Briefs chat. <see cref="JobRuns.Start"/> decides; everything it
/// returns commits in one transaction with the run's turn id on the job, so a run posts its trigger once.
/// </summary>
public static class RunJobHandler
{
    /// <summary>
    /// A lost version check is retried, from the top: the retry finds the chat another run made (the room's version) or the job's
    /// change that won (a pause, a run that started), and decides again (skill wolverine-messaging-resiliency-policies).
    /// </summary>
    public static void Configure(HandlerChain chain) => chain.OnException<ConcurrencyException>().RetryTimes(3);

    public static async Task<(Job?, Organization?, Person?, AgentDefinition?, Room?, IEventStream<ConversationThread>?, SpendCapVerdict)> LoadAsync(RunJob run,
        IDocumentSession session, ISpendCapEnforcer spendCaps, CancellationToken ct)
    {
        // A run acts for the job's owner already, and found the job by the id it holds: no owner check (JobStore.LoadAsync). Only the
        // owner's own private room is read below, so nothing here can post anywhere else.
        var job = await JobStore.LoadAsync(session, run.JobId, ct);
        if (job is not { State: JobState.On } || job.Run is not { } current || current.RunId != run.RunId || current.TurnId is not null)
            return (null, null, null, null, null, null, SpendCapVerdict.Permit);

        var batch = session.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(job.OrgId);
        var ownerRead = batch.Load<Person>(job.Owner);
        var agentRead = batch.Load<AgentDefinition>(job.Agent);
        var roomRead = AgentId.TryParse(job.Agent, out var agentId)
            ? batch.Load<Room>(job.EffectiveRoomId(agentId))
            : null;
        await batch.Execute(ct);

        if (await orgRead is not { } org)
            return (null, null, null, null, null, null, SpendCapVerdict.Permit);
        if (org.JobsPaused) return (job, org, null, null, null, null, SpendCapVerdict.Permit);

        var owner = await ownerRead;
        var agent = await agentRead;
        var room = roomRead is not null ? await roomRead : null;
        var spendCap = SpendCapVerdict.Permit;
        if (job.Instruction is not null && agent is { Runtime: AgentRuntimeKind.Native })
        {
            var chain = agent.Chain.Select(c => (c.Provider, c.Model)).ToList();
            var (allowedEntry, primaryVerdict) = await spendCaps.FindFirstAllowedChainEntryAsync(
                job.OrgId, job.Owner, chain, ct: ct);
            if (allowedEntry is null && primaryVerdict.Blocked)
                spendCap = primaryVerdict;
        }
        // Idiom deviation: the chat's stream id comes from a loaded document (the room's BriefsThreadId), so [WriteAggregate] cannot
        // name it (the Admin PR's finding); it is locked here, after the checks above, as PostMessage's Post locks its chat after its
        // gate. The lock serialises this run with every other writer of the chat (people, turns, other jobs' runs).
        var chat = room?.BriefsThreadId is { } briefs
            ? await session.Events.FetchForExclusiveWriting<ConversationThread>(briefs, ct)
            : null;
        return (job, org, owner, agent, room, chat, spendCap);
    }

    public static HandlerContinuation Validate(Job? job) => job is null ? HandlerContinuation.Stop : HandlerContinuation.Continue;

    public static (IEnumerable<IMartenOp>, OutgoingMessages) Handle(RunJob run, Job job, Organization org, Person? owner, AgentDefinition? agent,
        Room? room, IEventStream<ConversationThread>? chat, SpendCapVerdict spendCap, JobSettings settings, TimeProvider clock) =>
        JobRuns.Start(job, org.JobsPaused, owner, agent, room, chat, settings.DailyTokens, clock.GetUtcNow(), spendCap);
}
