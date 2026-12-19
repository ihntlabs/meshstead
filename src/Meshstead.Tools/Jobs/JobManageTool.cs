using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JasperFx;
using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>job_manage</c> (scheduling design §3): creates, changes, pauses, resumes or deletes one of the speaker's jobs with this agent, only
/// in their own private chat with it and never from a job's own run. A plain job (one with no check: it only runs its instruction on its
/// schedule) is created, changed or resumed at once when the owner asks in their own words in a chat that has read nothing from outside
/// (<see cref="JobTools.InPrivateChatBySpeaker"/>, friction slice 2, owner ruling 2026-11-18), one create per reply
/// (<see cref="JobIds.NoCardJobId"/>), and the answer tells the agent to say what was set up, what it does, and that the Jobs page pauses or
/// deletes it; a delete from such a turn asks nothing for any job. Every other create, update, resume and delete waits for the speaker on a
/// card the server writes from the parsed definition (<see cref="JobCard"/>), approved once or not at all (no turn key, no standing key):
/// a job with a check, before or after the change (so adding a check, the one way a change widens what a job can do, is carded), a second
/// create in one reply, and any call after outside content (the reply's own reading or the chat's mark, <c>ToolSends.ReadOutsideFor</c>).
/// A pause asks nothing, because it only narrows. Everything that would refuse the call is found before any card, and found again at the grant (the handler asks the need
/// again), so an update whose job changed while its card waited, or a time that has passed since, stores nothing. A
/// <see cref="ToolEffect.Write"/>, so each call is claimed and runs once.
/// <para>
/// A job's name and instruction reach the model as the owner's own words at every run (Task 2), so a character nobody can see on a card
/// (a text-direction mark, a zero-width character, a Unicode tag character, a control character) is refused in either, at create and at
/// update; and a stored instruction replays unattended, so one proposed after outside content is stored only once its owner has read it on
/// its card.
/// </para>
/// </summary>
public sealed partial class JobManageTool : ITool
{
    // Every sentence the call can answer with: plain, with no first person, saying what is true and what to do next.
    internal const string WrongPlace = "Jobs can only be set up, changed or listed in a private chat with this agent. Ask there.";
    internal const string JobTurn = "A scheduled job's run can't set up, change or list jobs.";
    internal const string NotMember = "Only a member of this org can set up jobs.";
    internal const string NotFound = "There is no such job. jobs_list shows the jobs there are.";
    // True both of a job that changed since its card and of a version that was never the job's: the tool can't tell the two apart.
    internal const string Changed = "That isn't the job's current version: it has changed, or the version is wrong. Use jobs_list to see it and ask again.";
    internal const string ChangedWhileSaving = "The job changed while this was being saved; ask again.";
    internal const string OneAtOnce = "Another job was set up in this reply at the same moment; ask again, and this one is shown on a card.";
    internal const string AlreadyRan = "That job has already run. Make a new one to run it again.";
    internal const string NothingChanged = "That update changes nothing. Send the fields that change, with the rest as jobs_list shows them.";
    internal const string NoName = "A job needs a name.";
    internal const string NameTooLong = "A job's name is at most 80 characters. Send a shorter one.";
    internal const string NameHidden =
        "A job's name can't hold invisible characters (such as zero-width or text-direction marks) or line breaks. Send it again as plain text.";
    internal const string NoInstruction = "A job needs an instruction: what the agent does each time it runs.";
    internal const string InstructionTooLong = "A job's instruction is at most 4,000 characters. Send a shorter one.";
    internal const string InstructionPadded = "A job's instruction can't hold more than 20 blank characters (spaces, tabs and the like) in a row "
        + "or more than two blank lines in a row, since they can hide what follows on the card. Send it again without them.";
    internal const string OnceTooFar = "A one-time job can be set at most 10 years ahead.";
    internal const string InstructionHidden =
        "A job's instruction can't hold invisible characters (such as zero-width or text-direction marks). Send it again as plain text.";
    internal const string OnceUnreadable = "\"once\" is a date and time on the person's own clock, such as 2026-11-24T07:00.";
    internal const string ActionRule = "\"action\" is one of create, update, pause, resume, delete.";
    internal const string PausedWhy = "Paused from the chat.";
    internal const string SharedRoomArrivalRefusal =
        "Shared-room jobs can't use personal mail or calendar arrival triggers; use a cron or one-time schedule instead.";
    // A check (Task 8b): refused before any card on the same rules as a name and an instruction, and on web_fetch's own address checks.
    internal const string CheckRule = "\"check\" is an object: \"fetch\", a list of 1 to 3 web addresses, and an optional \"script\".";
    internal const string CheckUrls = "A check fetches 1 to 3 web addresses.";
    internal const string CheckAddress = "Each address a check fetches must be a full http:// or https:// address of at most 2,048 characters, "
        + "with nothing in it shaped like a key or token.";
    internal const string CheckHidden = "A check's addresses and script can't hold invisible characters (such as zero-width or text-direction "
        + "marks), and an address can't hold a line break or a space. Send them again as plain text.";
    internal const string ScriptTooLong = "A check's script is at most 8,000 characters. Send a shorter one.";
    internal const string ScriptPadded = "A check's script can't hold more than 20 blank characters (spaces, tabs and the like) in a row "
        + "or more than two blank lines in a row, since they can hide what follows on the card. Send it again without them.";
    internal const string NoSandbox = "Scripts can't run here: the sandbox isn't set up. Leave the script out, or ask an admin to set one up.";
    internal const string KeysUnchecked = "The check's addresses couldn't be checked for keys, so nothing was set up; ask again.";

    internal static string NeedsId(string action) => $"\"{action}\" needs the job's id, as jobs_list shows it.";
    internal static string NeedsVersion(string action) => $"\"{action}\" needs the job's version, as jobs_list shows it.";
    private static string NotText(string field) => $"\"{field}\" must be text.";

    /// <summary>The longest name a job may have, in characters (Unicode scalar values).</summary>
    public const int MaxNameChars = 80;

    /// <summary>
    /// The longest instruction a job may have, in characters (Unicode scalar values): it is read in full on the card and posted at every run.
    /// A check's script, which is read once on its card, may have 8,000 (spec §5).
    /// </summary>
    public const int MaxInstructionChars = 4_000;

    /// <summary>
    /// The longest run of blank characters an instruction may hold (a tab, any Unicode space, the braille blank); a longer one can push what
    /// follows out of sight on the card.
    /// </summary>
    public const int MaxSpaceRun = 20;

    /// <summary>How far ahead a one-time job may be set.</summary>
    public const int MaxYearsAhead = 10;

    private const string Description =
        "Sets up, changes, pauses, resumes or deletes one of the person's scheduled jobs with this agent, when they ask; only in their "
        + "private chat with you. Posts to their private Briefs & alerts chat by default, or an optional shared room (target_room). "
        + "A job with a check, shared-room target, or any change after outside content waits on an approval card; the rest stores at once. "
        + "Say a job is set up only when the result says so. Schedule: cron (5 fields in the person's time zone, >=5 min apart) or once "
        + "(YYYY-MM-DDTHH:MM local). update sends jobs_list fields plus id and version; resume/delete send id and version; pause sends id. "
        + "A check (1–3 URLs, optional script) wakes the agent only on new output.";

    private const string Schema =
        """{"type":"object","properties":{"action":{"type":"string","enum":["create","update","pause","resume","delete"]},"id":{"type":"string","description":"The job's id, from jobs_list. Not for create."},"version":{"type":"string","description":"The job's version, from jobs_list. For update, resume and delete."},"name":{"type":"string","maxLength":80,"description":"A short name, such as Weekly summary."},"cron":{"type":"string","description":"A repeating schedule: five cron fields in the person's time zone, such as 0 8 * * 1 for Mondays at 8:00."},"once":{"type":"string","description":"One date and time on the person's own clock, with no offset, such as 2026-11-24T07:00."},"instruction":{"type":"string","maxLength":4000,"description":"What to do each time it runs, in the person's words. Optional with a check, whose output is then posted as it is."},"target_room":{"type":"string","description":"Optional: shared room id or name to post results in instead of private Briefs & alerts. Pass \"private\" or empty on update to switch back to private."},"secrets":{"type":"array","items":{"type":"string"},"description":"Optional saved secret names (for example SSH keys or API tokens) to pre-authorize for this private job's unattended runs. Shows an approval card."},"check":{"type":"object","description":"Optional: what to look at before each run, so the agent runs only when something is new.","properties":{"fetch":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":3,"description":"1 to 3 full http:// or https:// addresses."},"script":{"type":"string","maxLength":8000,"description":"Optional: a script run on the fetched pages (input/1.txt…), whose printed output is what is checked. A first line such as #!/usr/bin/env python3 picks the language; bash otherwise."}},"required":["fetch"]},"arrival":{"type":"object","description":"Optional: mail, calendar, or inbound webhook arrival trigger. When set, cron/once are optional (and omitted for webhook).","properties":{"source":{"type":"string","enum":["mail","calendar","mail_and_calendar","webhook"]},"mode":{"type":"string","enum":["on_arrival","always"],"description":"on_arrival wakes only on new items; always builds fresh brief context every run."},"account_id":{"type":"string","description":"Optional MailCalAccount UUID."},"folder":{"type":"string"},"from":{"type":"string"},"subject":{"type":"string"},"unread_only":{"type":"boolean"},"lookahead_hours":{"type":"integer","minimum":1,"maximum":168},"poll_interval_minutes":{"type":"integer","minimum":5,"maximum":1440},"webhook_id":{"type":"string","description":"InboundWebhook UUID when source is webhook."},"event_filter":{"type":"string","description":"Optional comma-separated event filter when source is webhook."}},"required":["source"]}},"required":["action"]}""";

    public ToolDefinition Definition { get; } = new(JobTools.Manage, Description, Schema, ToolEffect.Write, TimeSpan.FromSeconds(10), Group: ToolGroups.Jobs);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        await using var query = services.GetRequiredService<IDocumentStore>().QuerySession();
        var plan = await PlanAsync(call, ctx, services, query, ct);
        if (plan.Refusal is { } refusal) return ApprovalNeed.Fails(refusal);
        if (plan.Card is not { } card) return null;
        if (plan.PlainPrivate)
        {
            return new ApprovalNeed(card, Scope.Person(ctx.Speaker))
            {
                TurnKey = "job:plain",
                TurnLabel = "Set up or change plain private schedules in the rest of this reply",
            };
        }
        // Unkeyed (check, arrival, shared room target, secrets, or delete): nothing but the owner's own "approve once" answers it.
        return new ApprovalNeed(card, Scope.Person(ctx.Speaker));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = SpeakerOnly(ctx);
        // Idiom deviation: a tool is not a Wolverine chain (ToolCallScope's note: ITool dispatch is the runtime the owner kept, K2/K11), so
        // there is no transactional middleware and no returned IStorageAction: the write opens its own session, decides again on what that
        // session loaded (JobStore, never an [Entity]), and commits it here.
        await using var session = services.GetRequiredService<IDocumentStore>().LightweightSession();
        var plan = await PlanAsync(call, ctx, services, session, ct);
        // The handler runs a call whose need is a card only once its owner approved that card, found again as it was asked.
        if (plan.Refusal is { } refusal) return ToolResult.Fail(refusal, visibility);

        var job = plan.Job!;
        switch (plan.Action)
        {
            case "create":
                session.Insert(job);
                break;
            case "delete":
                session.Delete(job);
                break;
            default:
                // Written against the version that was loaded and checked (for an update, the one its card was bound to).
                session.UpdateExpectedVersion(job, plan.Version);
                break;
        }
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (ConcurrencyException)
        {
            return ToolResult.Fail(ChangedWhileSaving, visibility);
        }
        catch (DocumentAlreadyExistsException)
        {
            // Two no-card creates of one reply at once: both took the reply's one id, and the other was stored first (M4).
            return ToolResult.Fail(OneAtOnce, visibility);
        }
        return ToolResult.Ok(plan.Done, visibility);
    }

    /// <summary>What every answer of the job tools is: for the speaker alone, since it can echo their jobs.</summary>
    internal static Visibility SpeakerOnly(TurnContext ctx) =>
        Visibility.Of(Scope.Person(ctx.Speaker));

    /// <summary>
    /// Where the job tools may not be used at all: a job's own run (any job initiator, a malformed one included: <see cref="Initiators.ByJob"/>),
    /// and anywhere but the speaker's own private chat with this agent, heard by them alone, so no card or list shows one person's jobs to
    /// anyone else (<see cref="JobTools.InPrivateChat"/>).
    /// </summary>
    internal static string? PlaceRefusal(TurnContext ctx) =>
        Initiators.ByJob(ctx.InitiatedBy) ? JobTurn
        : !JobTools.InPrivateChat(ctx) ? WrongPlace
        : null;

    /// <summary>
    /// What a call would do, or why it can't: the place and the speaker first, then everything the call names, loaded through
    /// <paramref name="session"/> (the job through <see cref="JobStore.OwnedAsync"/> only), then <see cref="Decide"/>.
    /// </summary>
    private static async Task<JobPlan> PlanAsync(ToolCall call, TurnContext ctx, IServiceProvider services, IQuerySession session,
        CancellationToken ct)
    {
        if (PlaceRefusal(ctx) is { } place) return JobPlan.Refused(place);

        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        if (!org.People.ContainsKey(ctx.Speaker)) return JobPlan.Refused(NotMember);

        var (args, unreadable) = JobArgs.Read(call.ArgumentsJson);
        if (unreadable is not null) return JobPlan.Refused(unreadable);

        // Only the owner's own message in their private chat may change a plain job with no card.
        var clean = JobTools.InPrivateChatBySpeaker(ctx);

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        // A check's addresses are checked against the same known secrets web_fetch checks every address against.
        IReadOnlyList<string> known = [];
        if (args!.Check is not null && args.Action is "create" or "update")
        {
            try
            {
                known = await services.GetRequiredService<WebFetchTool>().KnownSecretsAsync(ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return JobPlan.Refused(KeysUnchecked);
            }
        }
        // A script needs the sandbox; an install with none can't run one (NoSandboxClient or RoutingSandboxClient wrapping it).
        var scripts = services.GetRequiredService<ISandboxClient>()
            is not (NoSandboxClient or Meshstead.WorkspaceBindings.RoutingSandboxClient { HasManagedSandbox: false });
        // One create per reply goes without a card (review 1, M4): a reply that has made its no-card job asks for the next one.
        var noCardId = JobIds.NoCardJobId(ctx.Turn.Value);
        var firstCreate = args.Action == "create" && clean
            && await JobStore.OwnedAsync(session, noCardId, ctx.Speaker.Value, ctx.Org.Value, ct) is null;
        var facts = new JobFacts(ctx, now, services.GetRequiredService<JobSettings>().DailyTokens, known, scripts, clean, firstCreate ? noCardId : null);

        if (args.Secrets is { Count: > 0 } requestedSecrets && args.Action is "create" or "update")
        {
            var secretStore = services.GetService<Meshstead.Secrets.UserSecretStore>();
            if (secretStore is null)
                return JobPlan.Refused("Saved secrets are not available on this server.");
            var saved = await secretStore.ListAsync(ctx.Org, ctx.Speaker, ct);
            var validNames = saved.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var s in requestedSecrets)
            {
                if (!validNames.Contains(s))
                    return JobPlan.Refused($"No saved secret named \"{s}\". Add it in Settings → Secrets.");
            }
        }

        if (args.Action is "create" or "update" && args.Arrival is { Source: not null } arr
            && string.Equals(arr.Source.Trim(), "webhook", StringComparison.OrdinalIgnoreCase))
        {
            if (!Guid.TryParse(arr.WebhookId?.Trim(), out var wid))
                return JobPlan.Refused("\"arrival.webhook_id\" must be a valid webhook UUID.");
            var webhookStore = services.GetService<InboundWebhookStore>();
            var webhook = webhookStore is not null ? await webhookStore.LoadAsync(session, ctx.Org.Value, wid, ct) : null;
            if (webhook is null)
                return JobPlan.Refused("The selected inbound webhook was not found in your organization.");
            var callerPerson = await session.LoadAsync<Person>(ctx.Speaker.Value, ct);
            if (callerPerson?.Role != OrgRole.Admin && !webhook.AllowMemberBinding)
                return JobPlan.Refused("This inbound webhook is restricted to organization admins.");
        }

        // A new job is made in its owner's zone as the org has it now; it is stored on the job and never follows a later change.
        if (args.Action == "create")
        {
            if (org.Zones is null || !org.Zones.TryGetValue(ctx.Speaker, out var zone)) return JobPlan.Refused(NotMember);
            var (targetId, targetName, targetRefusal) = await ResolveTargetRoomAsync(args.TargetRoom, ctx, session, ct);
            if (targetRefusal is not null) return JobPlan.Refused(targetRefusal);
            return Decide(args, facts, zone, null, targetId, targetName);
        }
        if (!Guid.TryParse(args.Id, out var id)) return JobPlan.Refused(NeedsId(args.Action));
        // OwnedAsync checks the owner and the org; it has no agent, so the agent is checked here. Anyone else's job, or this person's with
        // another agent, reads as no job at all.
        var job = await JobStore.OwnedAsync(session, id, ctx.Speaker.Value, ctx.Org.Value, ct);
        if (job is null || job.Agent != ctx.Agent.Value) return JobPlan.Refused(NotFound);

        string? existingRoomName = job.TargetRoomId is { } existingTid
            ? (await session.LoadAsync<Room>(existingTid, ct))?.Name
            : null;
        Guid? nextTargetId = job.TargetRoomId;
        string? nextTargetName = existingRoomName;
        if (args.Action == "update" && args.TargetRoom is not null)
        {
            var (resolvedId, resolvedName, targetRefusal) = await ResolveTargetRoomAsync(args.TargetRoom, ctx, session, ct);
            if (targetRefusal is not null) return JobPlan.Refused(targetRefusal);
            nextTargetId = resolvedId;
            nextTargetName = resolvedName;
        }
        return Decide(args, facts, job.TimeZone, job, nextTargetId, nextTargetName, existingRoomName);
    }

    private static async Task<(Guid? RoomId, string? RoomName, string? Refusal)> ResolveTargetRoomAsync(
        string? raw, TurnContext ctx, IQuerySession session, CancellationToken ct)
    {
        if (raw is null) return (null, null, null);
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, "private", StringComparison.OrdinalIgnoreCase))
            return (null, null, null);

        Room? room = null;
        if (Guid.TryParse(trimmed, out var roomId))
        {
            var loaded = await session.LoadAsync<Room>(roomId, ct);
            if (loaded is not null && loaded.OrgId == ctx.Org.Value && loaded.Kind == RoomKind.Shared && !loaded.Gone)
                room = loaded;
        }
        else
        {
            var shared = await session.Query<Room>()
                .Where(r => r.OrgId == ctx.Org.Value && r.Kind == RoomKind.Shared && r.DeletingAt == null)
                .ToListAsync(ct);
            var matches = shared.Where(r => string.Equals(r.Name, trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 1)
                return (null, null, $"More than one shared room is named \"{trimmed}\". Use its room id instead.");
            room = matches.FirstOrDefault();
        }

        if (room is null) return (null, null, $"There is no shared room named \"{trimmed}\".");
        if (room.Archived) return (null, null, "That shared room is archived. Restore it before targeting a job there.");
        if (!room.People.Contains(ctx.Speaker.Value)) return (null, null, "You aren't in that shared room.");
        if (!room.Agents.Contains(ctx.Agent.Value)) return (null, null, "This agent isn't in that shared room.");
        return (room.Id, room.Name, null);
    }

    /// <summary>
    /// What the call can see, beside its arguments. <see cref="Clean"/>: the owner's own message in their private chat, which has read
    /// nothing from outside; only then is a plain job changed, or any job deleted, with no card. <see cref="NoCardId"/>: for a create, the
    /// reply's one no-card job id while the reply has not used it; null otherwise (the create is carded).
    /// </summary>
    private sealed record JobFacts(TurnContext Ctx, DateTimeOffset Now, long DailyTokens, IReadOnlyList<string> Known, bool Scripts, bool Clean,
        Guid? NoCardId = null);

    /// <summary>
    /// The decision, pure: from the arguments, the facts, the zone the job's times are read in (the owner's for a create, the job's own
    /// after that) and the speaker's job the call names (null for a create), what is stored, what its card says, and what the call answers.
    /// A plain job, before and after the call, changed from a clean turn (<see cref="JobFacts.Clean"/>) has no card (a create, only the
    /// reply's first), and its answer carries the notice the agent passes on (<see cref="Notice"/>); a delete from a clean turn has no card
    /// and no notice, whatever the job, since it only narrows.
    /// </summary>
    private static JobPlan Decide(JobArgs args, JobFacts facts, string zone, Job? job,
        Guid? targetRoomId = null, string? targetRoomName = null, string? existingRoomName = null)
    {
        var (ctx, now, daily) = (facts.Ctx, facts.Now, facts.DailyTokens);
        switch (args.Action)
        {
            case "create":
            {
                var (d, refusal) = Checked(args, zone, now, facts.Known, facts.Scripts);
                if (refusal is not null) return JobPlan.Refused(refusal);
                if (targetRoomId is not null && d!.Arrival is { Source: not JobArrivalSource.Webhook }) return JobPlan.Refused(SharedRoomArrivalRefusal);
                var requestedSecrets = args.Secrets ?? [];
                if (targetRoomId is not null && requestedSecrets.Count > 0)
                    return JobPlan.Refused("Shared-room jobs can't use saved secrets.");
                var created = new Job
                {
                    Id = default, OrgId = ctx.Org.Value, Owner = ctx.Speaker.Value, Agent = ctx.Agent.Value, Name = d!.Name,
                    Schedule = d.Schedule, TimeZone = zone, Instruction = d.Instruction, Check = d.Check, Arrival = d.Arrival,
                    TargetRoomId = targetRoomId, Secrets = [.. requestedSecrets], State = JobState.On,
                };
                var next = JobTimes.Next(created, now);
                created.NextRunAt = next;
                var plainPrivate = d.Check is null && d.Arrival is null && targetRoomId is null && requestedSecrets.Count == 0;
                // The clean gate again (PlanAsync gives NoCardId only to a clean create): defence in depth (review 2, N4).
                // Shared-room jobs and jobs with pre-authorized secrets always show an approval card.
                var noCard = facts.Clean && facts.NoCardId is not null && plainPrivate;
                created.Id = noCard ? facts.NoCardId!.Value : Guid.NewGuid();
                var nextTimes = d.Schedule.Cron is null && d.Schedule.Once is null && next is { } n ? (IReadOnlyList<DateTimeOffset>)[n] : JobTimes.NextThree(d.Schedule, zone, now);
                var done = $"The job {d.Name} is set up. Its id is {created.Id}; its next run is {NextRun(next, zone)}.";
                return noCard
                    ? new JobPlan(null, "create", created, default, null, done + Notice($"Set up {d.Name}", d.Schedule, zone, d.Instruction), PlainPrivate: true)
                    : new JobPlan(null, "create", created, default,
                        JobCard.Create(d.Name, d.Schedule, zone, d.Instruction, nextTimes, daily, d.Check, d.Arrival, targetRoomName, created.Secrets), done, PlainPrivate: plainPrivate);
            }
            case "update":
            {
                if (Bound(args, job) is { } stale) return JobPlan.Refused(stale);
                var version = job.Version;
                if (job.State == JobState.Done) return JobPlan.Refused(AlreadyRan);
                var (d, refusal) = Checked(args, zone, now, facts.Known, facts.Scripts);
                if (refusal is not null) return JobPlan.Refused(refusal);
                if (targetRoomId is not null && d!.Arrival is { Source: not JobArrivalSource.Webhook }) return JobPlan.Refused(SharedRoomArrivalRefusal);
                var nextSecrets = args.Secrets is not null ? [.. args.Secrets] : new List<string>(job.Secrets);
                if (targetRoomId is not null && nextSecrets.Count > 0)
                    return JobPlan.Refused("Shared-room jobs can't use saved secrets.");
                var secretsChanged = args.Secrets is not null && !nextSecrets.SequenceEqual(job.Secrets, StringComparer.OrdinalIgnoreCase);
                if (d!.Name == job.Name && d.Schedule == job.Schedule && d.Instruction == job.Instruction && JobCard.SameCheck(d.Check, job.Check) && JobCard.SameArrival(d.Arrival, job.Arrival) && targetRoomId == job.TargetRoomId && !secretsChanged)
                    return JobPlan.Refused(NothingChanged);

                // Plain before and after: adding a check, arrival trigger, shared room target, or secrets is carded.
                var targetChanged = targetRoomId != job.TargetRoomId;
                var behaviorChanged = d.Instruction != job.Instruction || !JobCard.SameCheck(d.Check, job.Check) || !JobCard.SameArrival(d.Arrival, job.Arrival) || targetChanged;
                var yoloReset = behaviorChanged && job.Yolo;
                var secretsReset = args.Secrets is null && (behaviorChanged || targetRoomId is not null) && job.Secrets.Count > 0;
                if (secretsReset) nextSecrets.Clear();
                var plainPrivate = job.Check is null && d.Check is null && job.Arrival is null && d.Arrival is null && job.TargetRoomId is null && targetRoomId is null && !secretsChanged && nextSecrets.Count == 0;
                var plain = facts.Clean && plainPrivate;
                // Its run, if one is under way, is left to end as it would (review 1, I2.3: a cleared run would let the next tick start a second turn
                // and a second card); a paused job stays paused.
                var next = d.Schedule.Cron is not null || d.Schedule.Once is not null
                    ? JobTimes.Next(d.Schedule, zone, now)
                    : d.Arrival is { } nextArrival
                        ? now.ToUniversalTime().AddMinutes(Math.Max((int)JobLimits.Floor.TotalMinutes, nextArrival.PollIntervalMinutes))
                        : null;
                var nextTimes = d.Schedule.Cron is null && d.Schedule.Once is null && next is { } n ? (IReadOnlyList<DateTimeOffset>)[n] : JobTimes.NextThree(d.Schedule, zone, now);
                var card = plain ? null : JobCard.Update(job, d.Name, d.Schedule, d.Instruction, nextTimes, daily, d.Check, d.Arrival, existingRoomName, targetRoomName, targetRoomId, nextSecrets);
                job.Name = d.Name;
                job.Schedule = d.Schedule;
                job.Instruction = d.Instruction;
                job.Check = d.Check;
                job.Arrival = d.Arrival;
                job.TargetRoomId = targetRoomId;
                job.NextRunAt = next;
                job.Secrets = nextSecrets;
                if (yoloReset) job.Yolo = false;
                if (behaviorChanged) job.AllowCodeShip = false;
                var done = job.State == JobState.Paused
                    ? $"The job {d.Name} is changed. It stays paused until it's resumed."
                    : $"The job {d.Name} is changed. Its next run is {NextRun(next, zone)}.";
                if (yoloReset) done += " Yolo mode was turned off because the job's instruction or check changed.";
                if (secretsReset) done += " Granted secrets were cleared because the job's instruction or check changed. Pass \"secrets\" in job_manage to re-authorize them on an approval card, or re-grant them on the Jobs page.";
                return new JobPlan(null, "update", job, version, card, plain ? done + Notice($"Changed {d.Name}", d.Schedule, zone, d.Instruction) : done, PlainPrivate: plainPrivate);
            }
            case "pause":
            {
                // Narrows, so it asks nothing; JobChanges leaves a run under way as it is.
                var version = job!.Version;
                var (paused, refusal) = JobChanges.Pause(job, ctx.Speaker.Value, PausedWhy);
                return refusal is not null ? JobPlan.Refused(refusal)
                    : new JobPlan(null, "pause", paused, version, null, $"The job {job.Name} is paused. It won't run until it's resumed.");
            }
            case "resume":
            {
                // Bound to the job its card showed, as an update and a delete are.
                if (Bound(args, job) is { } stale) return JobPlan.Refused(stale);
                var version = job.Version;
                var (resumed, refusal) = JobChanges.Resume(job, now);
                if (refusal is not null) return JobPlan.Refused(refusal);
                var done = $"The job {job.Name} is on again. Its next run is {NextRun(job.NextRunAt, zone)}.";
                var nextTimes = job.Schedule.Cron is null && job.Schedule.Once is null && job.NextRunAt is { } n
                    ? (IReadOnlyList<DateTimeOffset>)[n]
                    : JobTimes.NextThree(job.Schedule, zone, now);
                var plainPrivate = job.Check is null && job.Arrival is null && job.TargetRoomId is null && job.Secrets.Count == 0;
                return facts.Clean && job.Check is null && job.Arrival is null && job.TargetRoomId is null
                    ? new JobPlan(null, "resume", resumed, version, null, done + Notice($"Turned {job.Name} back on", job.Schedule, zone, job.Instruction), PlainPrivate: plainPrivate)
                    : new JobPlan(null, "resume", resumed, version, JobCard.Resume(job, nextTimes, daily, existingRoomName), done, PlainPrivate: plainPrivate);
            }
            default:
                if (Bound(args, job) is { } gone) return JobPlan.Refused(gone);
                // A delete only narrows, so a clean turn asks nothing for any job, with a check or without (coordinator ruling, review 1 N3).
                return new JobPlan(null, "delete", job, job.Version, facts.Clean ? null : JobCard.Delete(job),
                    $"The job {job.Name} is deleted.");
        }
    }

    /// <summary>
    /// Why a call that changes an existing job on a card (an update, a resume, a delete) is not the job as it now is, or null when it is: it
    /// names the version jobs_list showed, and that is still the job's. The need is asked again at the grant, so a job that changed while
    /// its card waited is refused there; the write is then made against that same version.
    /// </summary>
    private static string? Bound(JobArgs args, [System.Diagnostics.CodeAnalysis.NotNull] Job? job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return !Guid.TryParse(args.Version, out var version) ? NeedsVersion(args.Action)
            : version != job.Version ? Changed
            : null;
    }

    /// <summary>
    /// What a job changed with no card adds to its answer: the line the agent is to pass on, naming what was set up, when it runs, what it
    /// does (its instruction on one line, cut to <see cref="NoticeChars"/> characters: review 1, M2), and where it is undone (the Jobs page
    /// pauses, resumes and deletes; it is the only place, besides this chat, that lists a person's jobs).
    /// </summary>
    internal static string Notice(string what, JobSchedule schedule, string zone, string? instruction) =>
        $" Tell the person: \"{what}: {JobTimes.Describe(schedule, zone)}. It does: {Sentence(Gist(instruction ?? ""))} You can pause or delete it on the Jobs page.\"";

    // The gist as a sentence: a full stop unless it already ends like one.
    private static string Sentence(string gist) => gist.Length > 0 && gist[^1] is '.' or '!' or '?' or '…' ? gist : gist + ".";

    /// <summary>How much of a job's instruction its no-card notice quotes.</summary>
    public const int NoticeChars = 200;

    /// <summary>The instruction on one line (each run of line breaks and blanks becomes one space), cut to <see cref="NoticeChars"/> characters with an ellipsis.</summary>
    private static string Gist(string instruction)
    {
        var line = WhiteRun().Replace(instruction, " ").Trim();
        var runes = line.EnumerateRunes().ToList();
        return runes.Count <= NoticeChars ? line : string.Concat(runes.Take(NoticeChars).Select(r => r.ToString())) + "…";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteRun();

    private static string NextRun(DateTimeOffset? next, string zone) => next is { } at ? $"{JobCard.When(at, zone)} ({zone})" : "none: no time is left";

    /// <summary>A job's definition as a create or an update gives it, checked. With a check or arrival trigger, the instruction may be left out.</summary>
    private sealed record JobDefinition(string Name, JobSchedule Schedule, string? Instruction, JobCheck? Check, JobArrivalTrigger? Arrival = null);

    /// <summary>
    /// The name, the instruction and the schedule of a create or an update, each checked: a name of 1 to 80 characters on one line, an
    /// instruction, neither holding a character nobody can see; then the schedule, read in <paramref name="zone"/> by <see cref="JobTimes.Parse"/>
    /// (a <c>once</c> as a clock reading, whatever offset it carries). Both are kept trimmed, exactly as the card shows them.
    /// </summary>
    private static (JobDefinition? Definition, string? Refusal) Checked(JobArgs args, string zone, DateTimeOffset now, IReadOnlyList<string> known,
        bool scripts)
    {
        var name = args.Name?.Trim() ?? "";
        if (name.Length == 0) return (null, NoName);
        if (Hidden(name, lineBreaks: false)) return (null, NameHidden);
        if (name.EnumerateRunes().Count() > MaxNameChars) return (null, NameTooLong);

        var (check, badCheck) = CheckOf(args.Check, known, scripts);
        if (badCheck is not null) return (null, badCheck);

        var (arrival, badArrival) = ArrivalOf(args.Arrival);
        if (badArrival is not null) return (null, badArrival);
        if (check is not null && arrival is not null)
            return (null, "A job cannot combine a web check and a mail/calendar arrival trigger.");

        var instruction = args.Instruction?.Trim() ?? "";
        // With a check or arrival trigger, a job may have no instruction: it then posts the check's output as it is (spec §2).
        if (instruction.Length == 0 && check is null && arrival is null) return (null, NoInstruction);
        if (instruction.EnumerateRunes().Count() > MaxInstructionChars) return (null, InstructionTooLong);
        if (Hidden(instruction, lineBreaks: true)) return (null, InstructionHidden);
        if (SpaceRun().IsMatch(instruction) || BlankLines().IsMatch(instruction)) return (null, InstructionPadded);

        JobSchedule? schedule;
        string? refusal;
        if (arrival?.Source == JobArrivalSource.Webhook
            && (!string.IsNullOrWhiteSpace(args.Cron) || !string.IsNullOrWhiteSpace(args.Once)))
        {
            return (null, "Webhook arrival jobs cannot have a cron or one-time schedule.");
        }
        if (arrival is not null && string.IsNullOrWhiteSpace(args.Cron) && string.IsNullOrWhiteSpace(args.Once))
        {
            if (string.IsNullOrWhiteSpace(zone) || !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
                return (null, $"Unknown time zone '{zone}'.");
            schedule = new JobSchedule(null, null);
            refusal = null;
        }
        else
        {
            DateTimeOffset? once = null;
            if (!string.IsNullOrWhiteSpace(args.Once))
            {
                if (ClockReading(args.Once) is not { } reading) return (null, OnceUnreadable);
                // The reading is on the owner's clock and now is UTC: a day either way does not matter at ten years.
                if (reading.DateTime > now.UtcDateTime.AddYears(MaxYearsAhead)) return (null, OnceTooFar);
                once = reading;
            }
            (schedule, refusal) = JobTimes.Parse(args.Cron, once, zone, now);
        }
        return refusal is not null ? (null, refusal) : (new JobDefinition(name, schedule!, instruction.Length == 0 ? null : instruction, check, arrival), null);
    }

    private static (JobArrivalTrigger? Arrival, string? Refusal) ArrivalOf(ArrivalArgs? args)
    {
        if (args is null) return (null, null);
        JobArrivalSource source;
        switch (args.Source?.Trim().ToLowerInvariant())
        {
            case "mail": source = JobArrivalSource.Mail; break;
            case "calendar": source = JobArrivalSource.Calendar; break;
            case "mail_and_calendar": source = JobArrivalSource.MailAndCalendar; break;
            case "webhook": source = JobArrivalSource.Webhook; break;
            default: return (null, "\"arrival.source\" must be mail, calendar, mail_and_calendar, or webhook.");
        }
        if (source == JobArrivalSource.Webhook)
        {
            if (!Guid.TryParse(args.WebhookId?.Trim(), out var webhookId))
                return (null, "\"arrival.webhook_id\" must be a valid webhook UUID.");
            return (new JobArrivalTrigger(
                source,
                JobArrivalMode.OnArrival,
                WebhookId: webhookId,
                EventFilter: string.IsNullOrWhiteSpace(args.EventFilter) ? null : args.EventFilter.Trim()), null);
        }
        var mode = args.Mode?.Trim().ToLowerInvariant() switch
        {
            null or "" or "on_arrival" => JobArrivalMode.OnArrival,
            "always" => JobArrivalMode.Always,
            _ => (JobArrivalMode)(-1),
        };
        if ((int)mode < 0) return (null, "\"arrival.mode\" must be on_arrival or always.");
        Guid? accountId = null;
        if (!string.IsNullOrWhiteSpace(args.AccountId))
        {
            if (!Guid.TryParse(args.AccountId.Trim(), out var parsed))
                return (null, "\"arrival.account_id\" must be a valid account UUID.");
            accountId = parsed;
        }
        var lookahead = Math.Clamp(args.LookaheadHours ?? 24, 1, 168);
        var poll = Math.Clamp(args.PollIntervalMinutes ?? 5, (int)JobLimits.Floor.TotalMinutes, 1440);
        return (new JobArrivalTrigger(
            source,
            mode,
            accountId,
            string.IsNullOrWhiteSpace(args.Folder) ? null : args.Folder.Trim(),
            string.IsNullOrWhiteSpace(args.From) ? null : args.From.Trim(),
            string.IsNullOrWhiteSpace(args.Subject) ? null : args.Subject.Trim(),
            args.UnreadOnly ?? true,
            lookahead,
            poll), null);
    }

    /// <summary>
    /// A check as it is stored, or why it can't be (Task 8b), before any card: 1 to <see cref="JobLimits.MaxCheckUrls"/> addresses, each
    /// trimmed, holding no character a card can't show and no blank, and passing <c>web_fetch</c>'s own checks against
    /// <paramref name="known"/> (<see cref="WebFetchTool.Fetchable"/>; the run checks them again as it fetches); and a script, trimmed (none
    /// when blank), of at most <see cref="JobLimits.MaxScriptChars"/> characters, held to the instruction's rules for hidden characters and
    /// padding. Null when the call has no check.
    /// </summary>
    private static (JobCheck? Check, string? Refusal) CheckOf(CheckArgs? args, IReadOnlyList<string> known, bool scripts)
    {
        if (args is null) return (null, null);
        if (args.Fetch.Count is 0 or > JobLimits.MaxCheckUrls) return (null, CheckUrls);
        var urls = new List<string>();
        foreach (var raw in args.Fetch)
        {
            var url = raw.Trim();
            if (Hidden(url, lineBreaks: false) || url.Any(c => char.IsWhiteSpace(c) || c == '\u2800')) return (null, CheckHidden);
            if (!WebFetchTool.Fetchable(url, known)) return (null, CheckAddress);
            urls.Add(url);
        }

        var script = args.Script?.Trim() ?? "";
        if (script.EnumerateRunes().Count() > JobLimits.MaxScriptChars) return (null, ScriptTooLong);
        if (Hidden(script, lineBreaks: true)) return (null, CheckHidden);
        if (SpaceRun().IsMatch(script) || BlankLines().IsMatch(script)) return (null, ScriptPadded);
        if (script.Length > 0 && !scripts) return (null, NoSandbox);
        return (new JobCheck(urls, script.Length == 0 ? null : script), null);
    }

    /// <summary>
    /// Whether <paramref name="text"/> holds a character a card can't show: any Unicode default-ignorable code point (<see cref="Ignorable"/>:
    /// text-direction marks and isolates, zero-width spaces and joiners, the byte-order mark, the soft hyphen, the Hangul fillers, the
    /// combining grapheme joiner, variation selectors, Unicode tag characters), any other format character, a line or paragraph separator,
    /// and any control character except, where <paramref name="lineBreaks"/> allows them, a tab and a line break. The one exception: a
    /// single text or emoji presentation selector (U+FE0E, U+FE0F) straight after a visible character, which shows as the
    /// character it follows (a sun with its emoji selector, say). A run of them, one at the start, or one after a space or another selector carries nothing visible.
    /// </summary>
    private static bool Hidden(string text, bool lineBreaks)
    {
        var afterBase = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is 0xFE0E or 0xFE0F)
            {
                if (!afterBase) return true;
                afterBase = false;
                continue;
            }
            if (Ignorable(rune.Value)) return true;
            var category = Rune.GetUnicodeCategory(rune);
            switch (category)
            {
                // A private-use or unassigned code point draws as a box or as nothing, as the font has it.
                case UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned:
                    return true;
                case UnicodeCategory.Control when !(lineBreaks && rune.Value is 0x09 or 0x0A or 0x0D):
                    return true;
            }
            afterBase = SelectorBase(rune, category);
        }
        return false;
    }

    /// <summary>
    /// Whether a presentation selector may follow <paramref name="rune"/>: a character an emoji is drawn from, so the selector shows as that
    /// emoji or its text form. Symbols (other, modifier and math), the decimal digits, <c>#</c> and <c>*</c> (the keycaps), and the emoji
    /// double exclamation and exclamation-question marks (U+203C, U+2049); never a letter, a mark, a space or the braille blank, after which a selector draws nothing and could carry a hidden
    /// channel (review 1, re-review r1).
    /// </summary>
    private static bool SelectorBase(Rune rune, UnicodeCategory category) =>
        rune.Value is '#' or '*' or 0x203C or 0x2049
        || (rune.Value != 0x2800 && category is UnicodeCategory.OtherSymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.MathSymbol
            or UnicodeCategory.DecimalDigitNumber);

    /// <summary>
    /// Unicode's <c>Default_Ignorable_Code_Point</c> (DerivedCoreProperties.txt), the characters a renderer draws as nothing, as ranges,
    /// since .NET has no API for the property. Unassigned code points in these ranges are included, as the property includes them.
    /// </summary>
    private static bool Ignorable(int c) => c is 0x00AD or 0x034F or 0x061C or (>= 0x115F and <= 0x1160) or (>= 0x17B4 and <= 0x17B5)
        or (>= 0x180B and <= 0x180F) or (>= 0x200B and <= 0x200F) or (>= 0x202A and <= 0x202E) or (>= 0x2060 and <= 0x206F) or 0x3164
        or (>= 0xFE00 and <= 0xFE0F) or 0xFEFF or 0xFFA0 or (>= 0x1BCA0 and <= 0x1BCA3) or (>= 0x1D173 and <= 0x1D17A)
        or (>= 0xE0000 and <= 0xE0FFF);

    /// <summary>
    /// More than <see cref="MaxSpaceRun"/> blank characters in a row: tabs, any Unicode space separator (the ASCII space, the no-break
    /// space, the ideographic space, U+2000 to U+200A, U+202F, U+205F) and the braille blank U+2800, which draws as nothing.
    /// </summary>
    [GeneratedRegex(@"[\t\p{Zs}\u2800]{21,}")]
    private static partial Regex SpaceRun();

    /// <summary>
    /// More than two blank lines in a row: four line breaks (LF, CR LF or CR) with nothing but blank characters (as <see cref="SpaceRun"/>
    /// counts them) between them. A CR LF is one break: a CR is a break of its own only when no LF follows it, so backtracking can't count
    /// a CR LF twice.
    /// </summary>
    [GeneratedRegex(@"(?:(?:\r\n|\r(?!\n)|\n)[\t\p{Zs}\u2800]*){4,}")]
    private static partial Regex BlankLines();

    /// <summary>
    /// The clock reading of a <c>once</c>: <c>2026-11-24T07:00</c>, with or without seconds (dropped: a job runs on the minute, and the
    /// card shows minutes), and with any offset or <c>Z</c> ignored, since the time is on the owner's own clock in the owner's zone. The
    /// result carries a zero offset, which <see cref="JobTimes.Parse"/> ignores as it reads the clock reading. Null for anything else.
    /// </summary>
    private static DateTimeOffset? ClockReading(string text)
    {
        if (OncePattern().Match(text.Trim()) is not { Success: true } m) return null;
        int N(int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);
        try
        {
            return new DateTimeOffset(N(1), N(2), N(3), N(4), N(5), 0, TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    // Seconds 00-59 and an offset of hours 00-23 and minutes 00-59, both ignored; the hour and minute are checked when they are read.
    [GeneratedRegex(@"^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})(?::[0-5]\d(?:\.\d{1,7})?)?(?:Z|[+-](?:[01]\d|2[0-3])(?::?[0-5]\d)?)?$")]
    private static partial Regex OncePattern();

    /// <summary>What a call would do: the action, the job as it would be stored (or deleted), the version it is written against, its card (null: it asks nothing), and its answer.</summary>
    private sealed record JobPlan(string? Refusal, string Action = "", Job? Job = null, Guid Version = default, string? Card = null, string Done = "", bool PlainPrivate = false)
    {
        public static JobPlan Refused(string why) => new(why);
    }

    /// <summary>A check as the call gives it: its addresses as text, in order, and its script, unchecked.</summary>
    private sealed record CheckArgs(List<string> Fetch, string? Script);

    private sealed record ArrivalArgs(
        string? Source,
        string? Mode,
        string? AccountId,
        string? Folder,
        string? From,
        string? Subject,
        bool? UnreadOnly,
        int? LookaheadHours,
        int? PollIntervalMinutes,
        string? WebhookId = null,
        string? EventFilter = null);

    /// <summary>The call's arguments, every one text or absent (a check, an object or absent); any other property is ignored.</summary>
    private sealed record JobArgs(string Action, string? Id, string? Version, string? Name, string? Cron, string? Once, string? Instruction,
        string? TargetRoom = null, CheckArgs? Check = null, ArrivalArgs? Arrival = null, IReadOnlyList<string>? Secrets = null)
    {
        private static readonly string[] Actions = ["create", "update", "pause", "resume", "delete"];

        public static (JobArgs? Args, string? Refusal) Read(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? bad = null;
            string? Text(string field)
            {
                if (!root.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) return null;
                if (value.ValueKind == JsonValueKind.String) return value.GetString();
                bad ??= NotText(field);
                return null;
            }

            var action = Text("action");
            var args = new JobArgs(action ?? "", Text("id"), Text("version"), Text("name"), Text("cron"), Text("once"), Text("instruction"),
                Text("target_room"), CheckIn(root, ref bad), ArrivalIn(root, ref bad), SecretsIn(root, ref bad));
            if (bad is not null) return (null, bad);
            return Actions.Contains(args.Action, StringComparer.Ordinal) ? (args, null) : (null, ActionRule);
        }

        private static IReadOnlyList<string>? SecretsIn(JsonElement root, ref string? bad)
        {
            if (!root.TryGetProperty("secrets", out var sec) || sec.ValueKind == JsonValueKind.Null) return null;
            if (sec.ValueKind != JsonValueKind.Array)
            {
                bad ??= "\"secrets\" must be a list of saved secret names.";
                return null;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            foreach (var item in sec.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || !Meshstead.Secrets.UserSecretRules.TryNormalizeName(item.GetString(), out var norm, out var err))
                {
                    bad ??= "Every entry in \"secrets\" must be a valid saved secret name.";
                    return null;
                }
                if (seen.Add(norm)) list.Add(norm);
            }
            if (list.Count > Meshstead.Secrets.UserSecretRules.MaxPerCommand)
            {
                bad ??= $"At most {Meshstead.Secrets.UserSecretRules.MaxPerCommand} secrets can be granted to a job.";
                return null;
            }
            return list;
        }

        private static ArrivalArgs? ArrivalIn(JsonElement root, ref string? bad)
        {
            if (!root.TryGetProperty("arrival", out var arr) || arr.ValueKind == JsonValueKind.Null) return null;
            if (arr.ValueKind != JsonValueKind.Object)
            {
                bad ??= "\"arrival\" must be a JSON object.";
                return null;
            }
            string? OptStr(string k) => arr.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
            bool? OptBool(string k) => arr.TryGetProperty(k, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;
            int? OptInt(string k) => arr.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : null;
            return new ArrivalArgs(
                OptStr("source"),
                OptStr("mode"),
                OptStr("account_id"),
                OptStr("folder"),
                OptStr("from"),
                OptStr("subject"),
                OptBool("unread_only"),
                OptInt("lookahead_hours"),
                OptInt("poll_interval_minutes"),
                OptStr("webhook_id"),
                OptStr("event_filter"));
        }

        /// <summary>The <c>check</c> object: absent or null is no check; <c>fetch</c> a list of text, <c>script</c> text or absent.</summary>
        private static CheckArgs? CheckIn(JsonElement root, ref string? bad)
        {
            if (!root.TryGetProperty("check", out var check) || check.ValueKind == JsonValueKind.Null) return null;
            if (check.ValueKind != JsonValueKind.Object || !check.TryGetProperty("fetch", out var fetch) || fetch.ValueKind != JsonValueKind.Array
                || fetch.EnumerateArray().Any(u => u.ValueKind != JsonValueKind.String))
            {
                bad ??= CheckRule;
                return null;
            }
            string? script = null;
            if (check.TryGetProperty("script", out var s) && s.ValueKind != JsonValueKind.Null)
            {
                if (s.ValueKind != JsonValueKind.String)
                {
                    bad ??= CheckRule;
                    return null;
                }
                script = s.GetString();
            }
            return new CheckArgs([.. fetch.EnumerateArray().Select(u => u.GetString()!)], script);
        }
    }
}
