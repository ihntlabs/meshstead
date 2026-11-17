using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JasperFx;
using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>job_manage</c> (scheduling design §3): creates, changes, pauses, resumes or deletes one of the speaker's jobs with this agent, only
/// in their own private chat with it and never from a job's own run. A create, an update, a resume and a delete wait for the speaker on
/// a card the server writes from the parsed definition (<see cref="JobCard"/>), approved once or not at all (no turn key, no standing key);
/// a pause asks nothing, because it only narrows. Everything that would refuse the call is found before any card, and found again at the
/// grant (the handler asks the need again), so an update whose job changed while its card waited, or a time that has passed since, stores
/// nothing. A <see cref="ToolEffect.Write"/>, so each call is claimed and runs once.
/// <para>
/// A job's name and instruction reach the model as the owner's own words at every run (Task 2), so a character nobody can see on a card
/// (a text-direction mark, a zero-width character, a Unicode tag character, a control character) is refused in either, at create and at
/// update; and a create or an update in a chat that read content from outside is refused, never carded, since a stored instruction
/// replays unattended.
/// </para>
/// </summary>
public sealed partial class JobManageTool : ITool
{
    // Every sentence the call can answer with: plain, with no first person, saying what is true and what to do next.
    internal const string WrongPlace = "Jobs can only be set up, changed or listed in a private chat with this agent. Ask there.";
    internal const string JobTurn = "A scheduled job's run can't set up, change or list jobs.";
    internal const string Guests = "Guests can't set up, change or resume jobs.";
    internal const string NotMember = "Only a member of this org can set up jobs.";
    internal const string Outside = "This reply read content from outside, so it can't set up or change a job; ask in a new chat.";
    internal const string NotFound = "There is no such job. jobs_list shows the jobs there are.";
    // True both of a job that changed since its card and of a version that was never the job's: the tool can't tell the two apart.
    internal const string Changed = "That isn't the job's current version: it has changed, or the version is wrong. Use jobs_list to see it and ask again.";
    internal const string ChangedWhileSaving = "The job changed while this was being saved; ask again.";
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
        "Sets up, changes, pauses, resumes or deletes one of the person's scheduled jobs with this agent; only in their private chat with you. "
        + "A job runs the instruction for the person at its times, and posts in their Briefs & alerts chat. create, update, resume and delete "
        + "wait for the person to approve a card that shows exactly what will be stored; pause takes effect at once. Give the schedule as "
        + "either cron (five fields: minute hour day-of-month month day-of-week, read in the person's time zone; no more often than every "
        + "5 minutes) or once (a date and time on the person's own clock, such as 2026-11-24T07:00). update sends the whole job as jobs_list "
        + "shows it, with its id and version, and the fields that change; resume and delete send its id and version; pause sends its id.";

    private const string Schema =
        """{"type":"object","properties":{"action":{"type":"string","enum":["create","update","pause","resume","delete"]},"id":{"type":"string","description":"The job's id, from jobs_list. Not for create."},"version":{"type":"string","description":"The job's version, from jobs_list. For update, resume and delete."},"name":{"type":"string","maxLength":80,"description":"A short name, such as Weekly summary."},"cron":{"type":"string","description":"A repeating schedule: five cron fields in the person's time zone, such as 0 8 * * 1 for Mondays at 8:00."},"once":{"type":"string","description":"One date and time on the person's own clock, with no offset, such as 2026-11-24T07:00."},"instruction":{"type":"string","maxLength":4000,"description":"What to do each time it runs, in the person's words."}},"required":["action"]}""";

    public ToolDefinition Definition { get; } = new(JobTools.Manage, Description, Schema, ToolEffect.Write, TimeSpan.FromSeconds(10));

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        await using var query = services.GetRequiredService<IDocumentStore>().QuerySession();
        var plan = await PlanAsync(call, ctx, services, query, ct);
        // No TurnKey and no StandingKey: nothing but the owner's own "approve once" answers a job's card.
        return plan.Refusal is { } refusal ? ApprovalNeed.Fails(refusal)
            : plan.Card is { } card ? new ApprovalNeed(card, Scope.Person(ctx.Speaker))
            : null;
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
        return ToolResult.Ok(plan.Done, visibility);
    }

    /// <summary>What every answer of the job tools is: for the speaker alone, since it can echo their jobs.</summary>
    internal static Visibility SpeakerOnly(TurnContext ctx) =>
        new(Scope.Person(ctx.Speaker), new HashSet<string>(StringComparer.Ordinal), new HashSet<PersonId>(), false);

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
        if (!org.People.TryGetValue(ctx.Speaker, out var role)) return JobPlan.Refused(NotMember);

        var (args, unreadable) = JobArgs.Read(call.ArgumentsJson);
        if (unreadable is not null) return JobPlan.Refused(unreadable);

        // A job spends its owner's tokens unattended (spec §2, review M9): members and admins own jobs, guests never. A guest who owns one
        // (made while a member; its run pauses it) may still pause it or delete it, which only narrow.
        if (role == OrgRole.Guest && args!.Action is "create" or "update" or "resume") return JobPlan.Refused(Guests);

        // A stored instruction replays unattended, so one proposed after reading a page or a mail would be a lasting injection (spec §3).
        // This reply's reading, as ToolSends.ReadOutside gives it: a result from outside in this reply's own steps, or a job's output post
        // anywhere in the chat's history (so a Briefs chat never clears, hence "a new chat"). A page an earlier reply read does not count,
        // as for skill_manage (skills Ruling 25): an accepted gap (review 1, I1), pinned by JobCardTests.known_gap_….
        if (args!.Action is "create" or "update" && services.GetRequiredService<ToolCallScope>().ReadOutside) return JobPlan.Refused(Outside);

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var facts = new JobFacts(ctx, now, services.GetRequiredService<JobSettings>().DailyTokens);

        // A new job is made in its owner's zone as the org has it now; it is stored on the job and never follows a later change.
        if (args.Action == "create")
            return org.Zones?.TryGetValue(ctx.Speaker, out var zone) == true ? Decide(args, facts, zone, null) : JobPlan.Refused(NotMember);
        if (!Guid.TryParse(args.Id, out var id)) return JobPlan.Refused(NeedsId(args.Action));
        // OwnedAsync checks the owner and the org; it has no agent, so the agent is checked here. Anyone else's job, or this person's with
        // another agent, reads as no job at all.
        var job = await JobStore.OwnedAsync(session, id, ctx.Speaker.Value, ctx.Org.Value, ct);
        return job is null || job.Agent != ctx.Agent.Value ? JobPlan.Refused(NotFound) : Decide(args, facts, job.TimeZone, job);
    }

    /// <summary>What the call can see, beside its arguments.</summary>
    private sealed record JobFacts(TurnContext Ctx, DateTimeOffset Now, long DailyTokens);

    /// <summary>
    /// The decision, pure: from the arguments, the facts, the zone the job's times are read in (the owner's for a create, the job's own
    /// after that) and the speaker's job the call names (null for a create), what is stored, what its card says, and what the call answers.
    /// </summary>
    private static JobPlan Decide(JobArgs args, JobFacts facts, string zone, Job? job)
    {
        var (ctx, now, daily) = (facts.Ctx, facts.Now, facts.DailyTokens);
        switch (args.Action)
        {
            case "create":
            {
                var (d, refusal) = Checked(args, zone, now);
                if (refusal is not null) return JobPlan.Refused(refusal);
                var next = JobTimes.Next(d!.Schedule, zone, now);
                var created = new Job
                {
                    Id = Guid.NewGuid(), OrgId = ctx.Org.Value, Owner = ctx.Speaker.Value, Agent = ctx.Agent.Value, Name = d.Name,
                    Schedule = d.Schedule, TimeZone = zone, Instruction = d.Instruction, State = JobState.On, NextRunAt = next,
                };
                return new JobPlan(null, "create", created, default,
                    JobCard.Create(d.Name, d.Schedule, zone, d.Instruction, JobTimes.NextThree(d.Schedule, zone, now), daily),
                    $"The job {d.Name} is set up. Its id is {created.Id}; its next run is {NextRun(next, zone)}.");
            }
            case "update":
            {
                if (Bound(args, job) is { } stale) return JobPlan.Refused(stale);
                var version = job.Version;
                if (job.State == JobState.Done) return JobPlan.Refused(AlreadyRan);
                var (d, refusal) = Checked(args, zone, now);
                if (refusal is not null) return JobPlan.Refused(refusal);
                if (d!.Name == job.Name && d.Schedule == job.Schedule && d.Instruction == job.Instruction) return JobPlan.Refused(NothingChanged);

                var card = JobCard.Update(job, d.Name, d.Schedule, d.Instruction, JobTimes.NextThree(d.Schedule, zone, now), daily);
                var next = JobTimes.Next(d.Schedule, zone, now);
                // Its run, if one is under way, is left to end as it would (review 1, I2.3: a cleared run would let the next tick start a second turn
                // and a second card); a paused job stays paused.
                job.Name = d.Name;
                job.Schedule = d.Schedule;
                job.Instruction = d.Instruction;
                job.NextRunAt = next;
                var done = job.State == JobState.Paused
                    ? $"The job {d.Name} is changed. It stays paused until it's resumed."
                    : $"The job {d.Name} is changed. Its next run is {NextRun(next, zone)}.";
                return new JobPlan(null, "update", job, version, card, done);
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
                return new JobPlan(null, "resume", resumed, version, JobCard.Resume(job, JobTimes.NextThree(job.Schedule, zone, now), daily),
                    $"The job {job.Name} is on again. Its next run is {NextRun(job.NextRunAt, zone)}.");
            }
            default:
                if (Bound(args, job) is { } gone) return JobPlan.Refused(gone);
                return new JobPlan(null, "delete", job, job.Version, JobCard.Delete(job), $"The job {job.Name} is deleted.");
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

    private static string NextRun(DateTimeOffset? next, string zone) => next is { } at ? $"{JobCard.When(at, zone)} ({zone})" : "none: no time is left";

    /// <summary>A job's definition as a create or an update gives it, checked.</summary>
    private sealed record JobDefinition(string Name, JobSchedule Schedule, string Instruction);

    /// <summary>
    /// The name, the instruction and the schedule of a create or an update, each checked: a name of 1 to 80 characters on one line, an
    /// instruction, neither holding a character nobody can see; then the schedule, read in <paramref name="zone"/> by <see cref="JobTimes.Parse"/>
    /// (a <c>once</c> as a clock reading, whatever offset it carries). Both are kept trimmed, exactly as the card shows them.
    /// </summary>
    private static (JobDefinition? Definition, string? Refusal) Checked(JobArgs args, string zone, DateTimeOffset now)
    {
        var name = args.Name?.Trim() ?? "";
        if (name.Length == 0) return (null, NoName);
        if (Hidden(name, lineBreaks: false)) return (null, NameHidden);
        if (name.EnumerateRunes().Count() > MaxNameChars) return (null, NameTooLong);

        var instruction = args.Instruction?.Trim() ?? "";
        if (instruction.Length == 0) return (null, NoInstruction);
        if (instruction.EnumerateRunes().Count() > MaxInstructionChars) return (null, InstructionTooLong);
        if (Hidden(instruction, lineBreaks: true)) return (null, InstructionHidden);
        if (SpaceRun().IsMatch(instruction) || BlankLines().IsMatch(instruction)) return (null, InstructionPadded);

        DateTimeOffset? once = null;
        if (!string.IsNullOrWhiteSpace(args.Once))
        {
            if (ClockReading(args.Once) is not { } reading) return (null, OnceUnreadable);
            // The reading is on the owner's clock and now is UTC: a day either way does not matter at ten years.
            if (reading.DateTime > now.UtcDateTime.AddYears(MaxYearsAhead)) return (null, OnceTooFar);
            once = reading;
        }
        var (schedule, refusal) = JobTimes.Parse(args.Cron, once, zone, now);
        return refusal is not null ? (null, refusal) : (new JobDefinition(name, schedule!, instruction), null);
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
    private sealed record JobPlan(string? Refusal, string Action = "", Job? Job = null, Guid Version = default, string? Card = null, string Done = "")
    {
        public static JobPlan Refused(string why) => new(why);
    }

    /// <summary>The call's arguments, every one text or absent; any other property is ignored.</summary>
    private sealed record JobArgs(string Action, string? Id, string? Version, string? Name, string? Cron, string? Once, string? Instruction)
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
            var args = new JobArgs(action ?? "", Text("id"), Text("version"), Text("name"), Text("cron"), Text("once"), Text("instruction"));
            if (bad is not null) return (null, bad);
            return Actions.Contains(args.Action, StringComparer.Ordinal) ? (args, null) : (null, ActionRule);
        }
    }
}
