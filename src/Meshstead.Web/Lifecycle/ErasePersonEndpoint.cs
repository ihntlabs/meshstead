using Marten;
using Marten.Patching;
using Meshstead.Apps;
using Meshstead.Boards;
using Meshstead.Jobs;
using Meshstead.Knowledge;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Lifecycle;

/// <summary>202 Accepted response returned by <c>POST /api/admin/people/{personId}/erase</c>.</summary>
public sealed record PersonErasureAccepted(Guid PersonId, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt)
    : AcceptResponse($"/api/admin/people/{PersonId}");

/// <summary>Non-PII counts snapshotted onto <see cref="PersonErasure"/> when account erasure begins.</summary>
public sealed record PersonEraseCounts(
    int PrivateRooms,
    int PersonalApps,
    int PersonalKnowledgeCollections,
    int PersonalBoards,
    int Memories,
    int Jobs,
    int StandingApprovals)
{
    public static readonly PersonEraseCounts Zero = new(0, 0, 0, 0, 0, 0, 0);
}

/// <summary>Preloaded state for <see cref="ErasePersonEndpoint"/>.</summary>
public sealed record PersonEraseAsk(
    Guid RequestedPersonId,
    PersonErasure? Existing,
    bool ExistingCrossOrg,
    Person? Target,
    int ActiveAdmins,
    PersonEraseCounts Counts);

/// <summary>Patches <see cref="PersonErasure.ResentAt"/> without replacing the versioned document on resend.</summary>
public sealed record PersonEraseResent(Guid PersonId, DateTimeOffset At) : IMartenOp
{
    public void Execute(IDocumentSession session) => session.Patch<PersonErasure>(PersonId).Set(e => e.ResentAt, At);
}

public static class ErasePersonEndpoint
{
    public const string SelfEraseTitle = "You cannot erase yourself.";
    public const string DeactivateFirstTitle = "Deactivate this member before erasing their data.";
    public const string NoActiveAdminTitle = "Cannot erase when no active admin remains in the organization.";

    public static async Task<PersonEraseAsk> LoadAsync(
        Guid personId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var existing = await session.LoadAsync<PersonErasure>(personId, ct);
        if (existing is not null)
        {
            return existing.OrgId != caller.OrgId
                ? new PersonEraseAsk(personId, null, ExistingCrossOrg: true, null, 0, PersonEraseCounts.Zero)
                : new PersonEraseAsk(personId, existing, ExistingCrossOrg: false, null, 0, PersonEraseCounts.Zero);
        }

        var personScope = Scope.Person(new PersonId(personId)).ToString();
        var batch = session.CreateBatchQuery();
        var targetRead = batch.Load<Person>(personId);
        var activeAdminsRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null && p.ErasedAt == null && p.Role == OrgRole.Admin)
            .Count();
        var privateRoomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Private && r.People.Contains(personId))
            .Count();
        var appsRead = AppStore.CountPersonal(batch, caller.OrgId, personId);
        var knowledgeRead = KnowledgeStore.CountPersonal(batch, caller.OrgId, personId);
        var boardsRead = BoardStore.CountPersonal(batch, caller.OrgId, personId);
        var notesRead = MemoryStore.CountInScope(batch, caller.OrgId, personScope);
        var learnedRead = LearnedStore.CountForPersonErase(batch, caller.OrgId, personScope, personId);
        var jobsRead = JobStore.AddMine(batch, personId, caller.OrgId);
        var approvalsRead = batch.Query<StandingApprovalRule>()
            .Where(r => r.OrgId == caller.OrgId && r.Owner == personId)
            .Count();
        await batch.Execute(ct);

        var target = await targetRead;
        if (target is null || target.OrgId != caller.OrgId)
            return new PersonEraseAsk(personId, null, ExistingCrossOrg: false, null, 0, PersonEraseCounts.Zero);

        var counts = new PersonEraseCounts(
            PrivateRooms: (int)await privateRoomsRead,
            PersonalApps: (int)await appsRead,
            PersonalKnowledgeCollections: (int)await knowledgeRead,
            PersonalBoards: (int)await boardsRead,
            Memories: (int)(await notesRead + await learnedRead),
            Jobs: (await jobsRead).Count,
            StandingApprovals: (int)await approvalsRead);

        return new PersonEraseAsk(
            personId,
            Existing: null,
            ExistingCrossOrg: false,
            Target: target,
            ActiveAdmins: (int)await activeAdminsRead,
            Counts: counts);
    }

    public static ProblemDetails Validate([NotBody] PersonEraseAsk ask, [NotBody] Person caller)
    {
        if (ask.ExistingCrossOrg)
            return Refusals.NotFound();

        if (ask.Existing is not null)
        {
            return ask.RequestedPersonId == caller.Id
                ? Refusals.Conflict(SelfEraseTitle)
                : WolverineContinue.NoProblems;
        }

        if (ask.Target is null || ask.Target.OrgId != caller.OrgId)
            return Refusals.NotFound();

        if (ask.Target.Id == caller.Id)
            return Refusals.Conflict(SelfEraseTitle);

        if (ask.Target.DisabledAt is null)
            return Refusals.Conflict(DeactivateFirstTitle);

        if (ask.ActiveAdmins == 0)
            return Refusals.Conflict(NoActiveAdminTitle);

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/people/{personId}/erase")]
    public static (PersonErasureAccepted, IEnumerable<IMartenOp>, OutgoingMessages) Post(
        [NotBody] PersonEraseAsk ask,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        if (ask.Existing is { } existing)
        {
            List<IMartenOp> resendOps = [];
            var resendCascade = new OutgoingMessages();
            if (existing.CompletedAt is null && DeletionAnswer.MayResend(existing.RequestedAt, existing.ResentAt, now))
            {
                resendOps.Add(new PersonEraseResent(existing.Id, now));
                resendCascade.Add(new ErasePerson(existing.Id));
            }
            return (new PersonErasureAccepted(existing.Id, existing.RequestedAt, existing.CompletedAt), resendOps, resendCascade);
        }

        var target = ask.Target!;
        ScrubPersonToTombstone(target, now);

        var erasure = new PersonErasure
        {
            Id = target.Id,
            OrgId = caller.OrgId,
            RequestedBy = caller.Id,
            RequestedAt = now,
            PrivateRooms = ask.Counts.PrivateRooms,
            PersonalApps = ask.Counts.PersonalApps,
            PersonalKnowledgeCollections = ask.Counts.PersonalKnowledgeCollections,
            PersonalBoards = ask.Counts.PersonalBoards,
            Memories = ask.Counts.Memories,
            Jobs = ask.Counts.Jobs,
            StandingApprovals = ask.Counts.StandingApprovals,
        };

        IMartenOp[] ops =
        [
            MartenOps.Store(target),
            MartenOps.Insert(erasure),
            MartenOps.Insert(OrgAudit.Of(caller.OrgId, OrgAuditKind.PersonErased, caller.Id, now, subject: target.Id)),
        ];
        OutgoingMessages cascade = [new ErasePerson(target.Id)];
        return (new PersonErasureAccepted(erasure.Id, erasure.RequestedAt, erasure.CompletedAt), ops, cascade);
    }

    /// <summary>Scrubs all personal profile fields and login flags on <paramref name="person"/> while preserving its tombstone invariant.</summary>
    public static void ScrubPersonToTombstone(Person person, DateTimeOffset now)
    {
        person.DisplayName = Person.ErasedDisplayName;
        person.TimeZone = "America/New_York";
        person.Units = UnitPreference.Auto;
        person.Email = null;
        person.EmailVerifiedAt = null;
        person.PendingEmail = null;
        person.EmailDigestEnabled = false;
        person.LastOfflineDigestSentAt = null;
        person.Location = null;
        person.About = null;
        person.HasLogin = false;
        person.DisabledAt ??= now;
        person.ErasedAt ??= now;
    }
}
