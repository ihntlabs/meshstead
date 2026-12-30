using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ReadMessagesEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue for
    /// someone in the chat's room, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// History as the caller may see it: audience = {caller}, through the single read path. A 404 problem (from
    /// <see cref="LoadAsync"/>) unless the caller is in the chat's room now.
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/messages")]
    public static async Task<IReadOnlyList<MessageView>> Get(
        Guid threadId,
        [NotBody] ConversationThread thread,
        [NotBody] Person caller,
        IQuerySession session,
        IConversationReader reader,
        IOrgSnapshotSource snapshots,
        TurnSettings turnSettings,
        TimeProvider clock,
        CancellationToken ct,
        int last = 100,
        long? beforeVersion = null)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var callerAudience = new HashSet<PersonId> { new(caller.Id) };
        var records = await reader.ReadAsync(new ThreadId(threadId), callerAudience, org, last, ct, beforeVersion);
        var names = await AuthorNames.LoadAsync(session, caller.OrgId, ct);

        var triggerIds = records
            .Where(r => r.AuthorKind != AuthorKind.Agent)
            .Select(r => r.Id)
            .Concat(records.Where(r => r.AuthorKind == AuthorKind.Agent && r.InReplyTo.HasValue).Select(r => r.InReplyTo!.Value))
            .Distinct()
            .ToArray();

        var rawAttempts = triggerIds.Length > 0
            ? await reader.ReadRegeneratedAttemptsAsync(new ThreadId(threadId), triggerIds, callerAudience, org, ct)
            : [];

        var attemptsBySlot = rawAttempts
            .Where(a => a.InReplyTo.HasValue)
            .GroupBy(a => (TriggerId: a.InReplyTo!.Value, Agent: a.AuthorId))
            .ToDictionary(g => g.Key, g => g.ToList());

        var views = records.Select(r =>
        {
            IReadOnlyList<MessageAttemptView>? attempts = null;
            if (r.AuthorKind == AuthorKind.Agent
                && r.InReplyTo is { } trigId
                && attemptsBySlot.TryGetValue((trigId, r.AuthorId), out var slotAttempts)
                && slotAttempts.Count > 1)
            {
                attempts = BuildAttemptViews(slotAttempts, names);
            }

            return new MessageView(
                r.Id, r.ThreadId, r.AuthorKind, r.AuthorId, names.For(r), r.Text, r.At, r.TurnId,
                MessageJob.Of(r), r.Fallback, MessageAttachmentView.ListOf(r), r.InReplyTo, r.AgentHop, r.EditedAt,
                MessageReactionGroupView.ListOf(r, names), Version: r.Version, RoutingNote: r.RoutingNote,
                Attempts: attempts);
        }).ToList();

        // Pagination-safe tail enrichment: attach Regenerate fallback replies and stopped turns onto views[^1]
        // without adding extra top-level array items so client `rows.length > 100` pagination stays exact.
        if (beforeVersion is null && records.Count > 0 && records[^1].AuthorKind != AuthorKind.Agent)
        {
            var lastRecord = records[^1];
            var inFlightAgents = await InFlightAgentsAsync(thread, session, turnSettings, clock, ct);
            var tailTurns = await session.Query<TurnRecord>()
                .Where(t => t.ThreadId == threadId && t.TriggerMessageId == lastRecord.Id)
                .ToListAsync(ct);

            var turnsByAgent = tailTurns
                .GroupBy(t => t.Agent, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(t => t.Status == TurnStatus.Queued ? 1 : 0)
                        .ThenByDescending(t => t.StartedAt ?? t.LastActivityAt ?? DateTimeOffset.MinValue)
                        .ThenByDescending(t => t.Id)
                        .ToList(),
                    StringComparer.Ordinal);

            var fallbackReplies = new List<MessageView>();
            var fallbackAgents = new HashSet<string>(StringComparer.Ordinal);
            var activeReplyAgents = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (slot, slotAttempts) in attemptsBySlot)
            {
                if (slot.TriggerId != lastRecord.Id) continue;
                if (slotAttempts.Any(a => a.SupersededAt is null))
                {
                    activeReplyAgents.Add(slot.Agent);
                    continue;
                }
                if (inFlightAgents.Contains(slot.Agent)) continue;

                var latest = slotAttempts[^1];
                turnsByAgent.TryGetValue(slot.Agent, out var agentTurns);
                var latestTurn = agentTurns?.FirstOrDefault(t => t.Status != TurnStatus.Skipped);

                fallbackReplies.Add(new MessageView(
                    latest.Id,
                    latest.ThreadId,
                    latest.AuthorKind,
                    latest.AuthorId,
                    names.For(latest),
                    latest.Text,
                    latest.At,
                    latestTurn?.Id ?? latest.TurnId,
                    MessageJob.Of(latest),
                    latest.Fallback,
                    MessageAttachmentView.ListOf(latest),
                    latest.InReplyTo,
                    latest.AgentHop,
                    latest.EditedAt,
                    MessageReactionGroupView.ListOf(latest, names),
                    Version: latest.Version,
                    RoutingNote: latest.RoutingNote,
                    Attempts: slotAttempts.Count > 1 ? BuildAttemptViews(slotAttempts, names) : null,
                    Superseded: true));
                fallbackAgents.Add(slot.Agent);
            }

            List<StoppedTurnView>? stoppedTurns = null;
            if (RegenerateTurnEndpoint.SpeakerOf(lastRecord) == caller.Id)
            {
                foreach (var (agent, agentTurns) in turnsByAgent)
                {
                    if (inFlightAgents.Contains(agent) || fallbackAgents.Contains(agent) || activeReplyAgents.Contains(agent))
                        continue;

                    var newestNonSuperseded = agentTurns.FirstOrDefault(t => t.SupersededAt is null);
                    if (newestNonSuperseded is { Status: TurnStatus.Passed }
                        && string.Equals(newestNonSuperseded.PassReason, StopReasons.Stopped, StringComparison.Ordinal))
                    {
                        stoppedTurns ??= [];
                        stoppedTurns.Add(new StoppedTurnView(newestNonSuperseded.Id, agent, names.Agent(agent)));
                    }
                }
            }

            if (fallbackReplies.Count > 0 || stoppedTurns is { Count: > 0 })
            {
                views[^1] = views[^1] with
                {
                    FallbackReplies = fallbackReplies.Count > 0 ? fallbackReplies : null,
                    StoppedTurns = stoppedTurns is { Count: > 0 } ? stoppedTurns : null,
                };
            }
        }

        return views;
    }

    internal static IReadOnlyList<MessageAttemptView> BuildAttemptViews(
        IReadOnlyList<MessageRecord> attempts,
        AuthorNames names) =>
        attempts.Select(a => new MessageAttemptView(
            a.Id,
            a.TurnId,
            a.Text,
            a.At,
            a.Fallback,
            a.RoutingNote,
            MessageAttachmentView.ListOf(a),
            MessageReactionGroupView.ListOf(a, names),
            Superseded: a.SupersededAt is not null)).ToList();

    private static async Task<HashSet<string>> InFlightAgentsAsync(
        ConversationThread thread,
        IQuerySession session,
        TurnSettings turnSettings,
        TimeProvider clock,
        CancellationToken ct)
    {
        var agents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in thread.PendingTurns.Values) agents.Add(agent);
        foreach (var agent in thread.PendingRequiredTurns.Values) agents.Add(agent);
        foreach (var agent in thread.ParkedTurns.Values) agents.Add(agent);
        foreach (var approval in thread.PendingApprovals.Values) agents.Add(approval.Agent);
        foreach (var waiting in thread.Waiting) agents.Add(waiting.Agent);

        if (thread.ActiveTurn is { } activeId && !string.IsNullOrEmpty(thread.ActiveAgent))
        {
            var batch = session.CreateBatchQuery();
            var recordRead = batch.Load<TurnRecord>(activeId);
            var leaseRead = batch.Load<TurnLeaseRecord>(activeId);
            await batch.Execute(ct);
            var activeRecord = await recordRead;
            var activeLease = await leaseRead;
            var expired = activeRecord is null
                || (TurnLease.End(activeRecord, turnSettings, activeLease) is { } end && end <= clock.GetUtcNow());
            if (!expired)
                agents.Add(thread.ActiveAgent);
        }

        return agents;
    }
}
