using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.MailCalendar;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.MailCalendar;

public class MailCalToolsAndTriggersTests
{
    [Fact]
    public void mail_cal_rules_validate_labels_and_host_port_endpoints()
    {
        MailCalRules.TryNormalizeLabel(" Work-Mail_1 ", out var norm, out var err).ShouldBeTrue();
        norm.ShouldBe("work-mail_1");
        err.ShouldBeNull();

        MailCalRules.TryNormalizeLabel("-bad", out _, out _).ShouldBeFalse();
        MailCalRules.TryNormalizeLabel("", out _, out _).ShouldBeFalse();

        MailCalRules.TryParseHostPort("IMAP.Example.com.", 993, out var host, out var port, out var canon, out _).ShouldBeTrue();
        host.ShouldBe("imap.example.com");
        port.ShouldBe(993);
        canon.ShouldBe("imap.example.com:993");

        MailCalRules.TryParseHostPort("[fd00::5]:143", 993, out var v6Host, out var v6Port, out var v6Canon, out _).ShouldBeTrue();
        v6Host.ShouldBe("fd00::5");
        v6Port.ShouldBe(143);
        v6Canon.ShouldBe("[fd00::5]:143");

        MailCalRules.TryParseHostPort("bad/path", 993, out _, out _, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void mail_calendar_plugin_registers_all_9_tools_and_known_secrets_while_core_stays_lean()
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection().AddMeshsteadTools(config);

        Type[] expectedPluginToolTypes =
        [
            typeof(RequestMailCalConfigTool),
            typeof(MailListAccountsTool),
            typeof(MailSearchTool),
            typeof(MailReadTool),
            typeof(MailDraftTool),
            typeof(MailSendTool),
            typeof(CalendarListEventsTool),
            typeof(CalendarCreateEventTool),
            typeof(CalendarUpdateEventTool),
        ];

        // Core tools alone do not register Mail & Calendar tools until MailCalendarPlugin is added.
        var coreToolTypes = services
            .Where(d => d.ServiceType == typeof(ITool) && d.ImplementationType is not null)
            .Select(d => d.ImplementationType!)
            .ToHashSet();
        foreach (var t in expectedPluginToolTypes)
            coreToolTypes.ShouldNotContain(t);

        services.AddMeshsteadPlugin(new MailCalendarPlugin());

        var registeredToolTypes = services
            .Where(d => d.ServiceType == typeof(ITool) && d.ImplementationType is not null)
            .Select(d => d.ImplementationType!)
            .ToHashSet();

        foreach (var t in expectedPluginToolTypes)
            registeredToolTypes.ShouldContain(t);

        ITool[] instances =
        [
            new MailListAccountsTool(),
            new MailSearchTool(),
            new MailReadTool(),
            new MailDraftTool(),
            new MailSendTool(),
            new CalendarListEventsTool(),
            new CalendarCreateEventTool(),
            new CalendarUpdateEventTool(),
        ];
        var catalog = new ToolRegistry(instances);
        catalog.All.Where(t => t.Group == ToolGroups.Mail).Select(t => t.Name)
            .ShouldBe(["mail_draft", "mail_list_accounts", "mail_read", "mail_search", "mail_send"]);
        catalog.All.Where(t => t.Group == ToolGroups.Calendar).Select(t => t.Name)
            .ShouldBe(["calendar_create_event", "calendar_list_events", "calendar_update_event"]);

        var plugin = new MailCalendarPlugin();
        var reg = services
            .Where(d => d.ServiceType == typeof(RegisteredPlugin) && d.ImplementationInstance is RegisteredPlugin rp && rp.Id == plugin.Id)
            .Select(d => (RegisteredPlugin)d.ImplementationInstance!)
            .ShouldHaveSingleItem();
        var pluginCatalog = new PluginCatalog([reg], [new RequestMailCalConfigTool(), .. instances], []);
        pluginCatalog.PluginOfTool("mail_list_accounts").ShouldBe(MailCalendarPlugin.PluginId);
        pluginCatalog.PluginOfTool("calendar_list_events").ShouldBe(MailCalendarPlugin.PluginId);
        pluginCatalog.PluginOfTool(MailCalConfigTools.RequestConfig).ShouldBe(MailCalendarPlugin.PluginId);
        pluginCatalog.PluginOfOAuthApp("google").ShouldBe(MailCalendarPlugin.PluginId);

        // Known secrets includes MailCalKnownSecrets.
        services.Any(d => d.ServiceType == typeof(IKnownSecrets) && d.ImplementationType == typeof(MailCalKnownSecrets)).ShouldBeTrue();
    }

    [Fact]
    public void mail_cal_access_enforces_private_turn_scoping()
    {
        var org = new OrgId(Guid.NewGuid());
        var speaker = new PersonId(Guid.NewGuid());
        var other = new PersonId(Guid.NewGuid());
        var thread = new ThreadId(Guid.NewGuid());
        var agent = new AgentId("jules");
        var privateRoom = new RoomId(Room.PrivateRoomId(speaker, agent));
        var onePersonSharedRoom = new RoomId(Guid.NewGuid());
        var turn = new TurnId(Guid.NewGuid());

        IReadOnlySet<PersonId> justSpeaker = new HashSet<PersonId> { speaker };
        IReadOnlySet<PersonId> sharedAudience = new HashSet<PersonId> { speaker, other };

        MailCalAccess.IsOwnPrivateTurn(new TurnContext(org, privateRoom, thread, speaker, justSpeaker, agent, null, [Initiators.Person(speaker)], turn))
            .ShouldBeTrue();
        MailCalAccess.IsOwnPrivateTurn(new TurnContext(org, privateRoom, thread, speaker, justSpeaker, agent, null, [Initiators.Job(Guid.NewGuid())], turn))
            .ShouldBeTrue();

        // A 1-person shared room is NOT the private room and must return false!
        MailCalAccess.IsOwnPrivateTurn(new TurnContext(org, onePersonSharedRoom, thread, speaker, justSpeaker, agent, null, [Initiators.Person(speaker)], turn))
            .ShouldBeFalse();

        // Shared audience or different initiator refuses.
        MailCalAccess.IsOwnPrivateTurn(new TurnContext(org, privateRoom, thread, speaker, sharedAudience, agent, null, [Initiators.Person(speaker)], turn))
            .ShouldBeFalse();
        MailCalAccess.IsOwnPrivateTurn(new TurnContext(org, privateRoom, thread, speaker, justSpeaker, agent, null, [Initiators.Person(other)], turn))
            .ShouldBeFalse();
    }

    [Fact]
    public void owner_for_and_bind_of_isolate_scopes()
    {
        var org = new OrgId(Guid.NewGuid());
        var alice = new PersonId(Guid.NewGuid());

        MailCalRules.OwnerFor(MailCalAccountScope.Personal, org, alice, null).ShouldBe(alice.Value);
        MailCalRules.OwnerFor(MailCalAccountScope.Org, org, null, null).ShouldBe(Guid.Empty);
        var billOwner = MailCalRules.OwnerFor(MailCalAccountScope.Agent, org, null, "Bill");
        billOwner.ShouldBe(MailCalRules.AgentOwnerId(org, new AgentId("bill")));
        billOwner.ShouldNotBe(MailCalRules.AgentOwnerId(org, new AgentId("jules")));

        var personal = new MailCalAccount
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Owner = alice.Value,
            Scope = MailCalAccountScope.Personal,
            AllowInSharedRoomsWithApproval = true,
            Kind = MailCalAccountKind.Google,
            AccountAddress = "alice@gmail.com",
            NormalizedLabel = "personal",
            Endpoint = "https://gmail.googleapis.com:443",
        };
        MailCalAccountStore.BindOf(personal).Origins.ShouldBe(["personal", "https://gmail.googleapis.com:443", "", "Personal", ""]);

        var orgAcct = new MailCalAccount
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Owner = Guid.Empty,
            Scope = MailCalAccountScope.Org,
            Kind = MailCalAccountKind.CalDav,
            AccountAddress = "family@home.test",
            NormalizedLabel = "family",
            Endpoint = "https://cal.home.test:443",
        };
        MailCalAccountStore.BindOf(orgAcct).Origins.ShouldBe(["family", "https://cal.home.test:443", "", "Org", ""]);

        var agentAcct = new MailCalAccount
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Owner = billOwner,
            Scope = MailCalAccountScope.Agent,
            AgentId = "bill",
            Kind = MailCalAccountKind.Jmap,
            AccountAddress = "bill@home.test",
            NormalizedLabel = "inbox",
            Endpoint = "https://api.fastmail.com:443",
        };
        MailCalAccountStore.BindOf(agentAcct).Origins.ShouldBe(["inbox", "https://api.fastmail.com:443", "", "Agent", "bill"]);
    }

    [Fact]
    public void shared_room_personal_approval_is_owner_only_even_against_org_admins()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var alice = new PersonId(Guid.NewGuid());
        var adminBob = new PersonId(Guid.NewGuid());
        var sharedRoom = new RoomId(Guid.NewGuid());
        var org = new OrgSnapshot(
            orgId,
            new Dictionary<PersonId, OrgRole> { [alice] = OrgRole.Member, [adminBob] = OrgRole.Admin },
            new Dictionary<RoomId, IReadOnlySet<PersonId>> { [sharedRoom] = new HashSet<PersonId> { alice, adminBob } });

        var card = new PendingApproval
        {
            TurnId = Guid.NewGuid(),
            Step = 1,
            CallId = "c1",
            Agent = "bill",
            Tool = MailSearchTool.Name,
            ArgumentsJson = """{"account":"personal:work"}""",
            Owner = alice.Value,
            Target = Scope.Person(alice).ToString(),
            Audience = [alice.Value, adminBob.Value],
            Reason = "Search emails in your personal account 'work'",
            RequestedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        };

        // Only Alice can approve; adminBob can deny but NEVER approve.
        ApprovalAuthority.For(alice, card, sharedRoom, org).ShouldBe((true, true));
        ApprovalAuthority.For(adminBob, card, sharedRoom, org).ShouldBe((false, true));
    }

    [Fact]
    public void prompt_builder_lists_eligible_mail_cal_accounts_in_tail_without_changing_head()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var alice = new PersonId(Guid.NewGuid());
        var sharedRoom = new RoomId(Guid.NewGuid());
        var thread = new ThreadId(Guid.NewGuid());
        var agent = new AgentDefinition { Id = "bill", DisplayName = "Bill", Provider = "fake", Model = "m", Tools = [MailSearchTool.Name] };
        var ctx = new TurnContext(orgId, sharedRoom, thread, alice, new HashSet<PersonId> { alice }, new AgentId("bill"), null, [Initiators.Person(alice)], new TurnId(Guid.NewGuid()));
        var names = new Dictionary<PersonId, string> { [alice] = "Alice" };

        var baseline = PromptBuilder.Build(ctx, agent, names, [], toolsOffered: true);
        var withMail = PromptBuilder.Build(ctx, agent, names, [], toolsOffered: true, mailCalAccounts:
        [
            new MailCalAccountSummary("work", MailCalAccountScope.Personal, null, null, true, false, RequiresSharedRoomApproval: true),
            new MailCalAccountSummary("family", MailCalAccountScope.Org, null, "family@home.test", false, true, RequiresSharedRoomApproval: false),
        ]);

        withMail[0].Text.ShouldBe(baseline[0].Text);
        withMail[^1].Text.ShouldContain("## Mail & calendar accounts available here");
        withMail[^1].Text.ShouldContain("`personal:work` (personal; mail) — Alice's personal account; every read or write here asks Alice for approval first");
        withMail[^1].Text.ShouldContain("`org:family` (org; calendar; family@home.test)");
    }

    [Fact]
    public void job_runs_arrival_check_and_activity_handler_drive_reactive_and_morning_brief_flows()
    {
        var clock = new ManualTime();
        var now = clock.GetUtcNow();
        var orgId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var agentId = "jules";
        var roomId = Room.PrivateRoomId(new PersonId(ownerId), new AgentId(agentId));

        var owner = new Person { Id = ownerId, OrgId = orgId, DisplayName = "Alice", Role = OrgRole.Member, TimeZone = "UTC" };
        var agent = new AgentDefinition { Id = agentId, OrgId = orgId, DisplayName = "Jules" };
        var room = new Room { Id = roomId, OrgId = orgId, People = [ownerId], Agents = [agentId] };
        var org = new Organization { Id = orgId, Name = "Home", JobsPaused = false };
        var scene = new JobScene(org, owner, agent, room, null, null);

        // 1. Reactive arrival-only job (no cron/once): NextRunAt advances by PollIntervalMinutes; Start emits RunArrivalCheck.
        var reactiveJob = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Owner = ownerId,
            Agent = agentId,
            Name = "Inbox Triage",
            Schedule = new JobSchedule(null, null),
            TimeZone = "UTC",
            Instruction = "Summarize new emails.",
            Arrival = new JobArrivalTrigger(JobArrivalSource.Mail, JobArrivalMode.OnArrival, accountId, PollIntervalMinutes: 10),
            State = JobState.On,
        };
        JobTimes.Next(reactiveJob, now).ShouldBe(now.AddMinutes(10));
        JobTimes.Describe(reactiveJob).ShouldContain("On mail arrival");

        // MailCalAccountActivityHandler immediately claims idle matching job and dispatches RunJob.
        var activity = new MailCalAccountActivity(orgId, ownerId, accountId, now);
        var (actOps, actOut) = MailCalAccountActivityHandler.Handle(activity, [reactiveJob], clock);
        actOps.Count().ShouldBe(1);
        reactiveJob.Run.ShouldNotBeNull();
        var runJob = actOut.OfType<RunJob>().ShouldHaveSingleItem();
        runJob.JobId.ShouldBe(reactiveJob.Id);

        // JobRuns.Start with Arrival != null and SeenDigest == null dispatches RunArrivalCheck.
        var (_, startOut) = JobRuns.Start(reactiveJob, jobsPaused: false, owner, agent, room, null, 1_000_000, now);
        var runCheck = startOut.OfType<RunArrivalCheck>().ShouldHaveSingleItem();
        runCheck.AccountId.ShouldBe(accountId);

        // RunArrivalCheckHandler.Handle with [SILENT] stores no artifact and sends ArrivalCheckDone.
        var (silentStorage, silentDone) = RunArrivalCheckHandler.Handle(runCheck, ArrivalCheckResult.Silent(now, "777:10", ["m:1"]), clock);
        silentDone.Output.ShouldBe(JobTools.Silent);
        var (_, silentCheckedOut) = JobRuns.ArrivalChecked(reactiveJob, silentDone, scene, now);
        silentCheckedOut.ShouldBeEmpty();
        reactiveJob.Run.ShouldBeNull();
        reactiveJob.Last!.Outcome.ShouldBe(JobOutcomes.NothingNew);
        reactiveJob.Arrival!.LastCursor.ShouldBe("777:10");
        reactiveJob.Arrival.SeenKeys.ShouldBe(["m:1"]);

        // 2. Morning Brief (cron + ArrivalMode.Always): ForceWake stores artifact and wakes gated turn even on identical text.
        var briefJob = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Owner = ownerId,
            Agent = agentId,
            Name = "Morning Brief",
            Schedule = new JobSchedule("0 7 * * *", null),
            TimeZone = "UTC",
            Instruction = "Deliver my morning briefing.",
            Arrival = new JobArrivalTrigger(JobArrivalSource.MailAndCalendar, JobArrivalMode.Always, LookaheadHours: 24),
            State = JobState.On,
            Digest = JobChecks.Digest("Briefing generated"),
            Run = new JobRun(Guid.NewGuid(), now, now, null, null, now),
        };
        var (_, briefOut) = JobRuns.Start(briefJob, jobsPaused: false, owner, agent, room, null, 1_000_000, now);
        var briefCheck = briefOut.OfType<RunArrivalCheck>().ShouldHaveSingleItem();
        var (artOp, briefDone) = RunArrivalCheckHandler.Handle(
            briefCheck,
            ArrivalCheckResult.Found("Briefing generated", now, null, null, forceWake: true),
            clock);
        briefDone.ForceWake.ShouldBeTrue();
        artOp.GetType().Name.ShouldContain("Store");

        var (_, briefCheckedOut) = JobRuns.ArrivalChecked(briefJob, briefDone, scene, now);
        briefCheckedOut.OfType<RunJob>().ShouldHaveSingleItem();
        briefJob.Run!.SeenDigest.ShouldNotBeNull();
    }

    [Fact]
    public void job_card_renders_arrival_trigger_summary_and_detects_equality()
    {
        var arr1 = new JobArrivalTrigger(JobArrivalSource.Mail, JobArrivalMode.OnArrival, Folder: "INBOX");
        var arr2 = new JobArrivalTrigger(JobArrivalSource.MailAndCalendar, JobArrivalMode.Always, LookaheadHours: 24);
        JobCard.SameArrival(arr1, arr1).ShouldBeTrue();
        JobCard.SameArrival(arr1, arr2).ShouldBeFalse();

        var card = JobCard.Create("Morning Brief", new JobSchedule("0 7 * * *", null), "UTC", "Give brief", [], 1_000_000, arrival: arr2);
        card.ShouldContain("Before each run it checks");
        card.ShouldContain("mail or calendar arrival");
    }

    [Fact]
    public void approval_policy_never_allows_yolo_on_mail_send_but_allows_person_scoped_draft()
    {
        var orgId = new OrgId(Guid.NewGuid());
        var alice = new PersonId(Guid.NewGuid());
        var bob = new PersonId(Guid.NewGuid());
        var roomId = new RoomId(Room.PrivateRoomId(alice, new AgentId("jules")));
        var org = new OrgSnapshot(
            orgId,
            new Dictionary<PersonId, OrgRole> { [alice] = OrgRole.Member, [bob] = OrgRole.Member },
            new Dictionary<RoomId, IReadOnlySet<PersonId>> { [roomId] = new HashSet<PersonId> { alice } });

        // mail_send produces no TurnKey / StandingKey -> MayYolo, MayAllowForTurn, MayAlwaysAllow are all false; only Alice can approve once.
        static PendingApproval MakeApproval(string tool, string? turnKey, string? standingKey, PersonId owner) => new()
        {
            TurnId = Guid.NewGuid(),
            Step = 1,
            CallId = "c1",
            Agent = "jules",
            Tool = tool,
            ArgumentsJson = "{}",
            Owner = owner.Value,
            Target = Scope.Person(owner).ToString(),
            Audience = [owner.Value],
            Reason = "Send email",
            RequestedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            TurnKey = turnKey,
            StandingKey = standingKey,
        };

        var sendApproval = MakeApproval(MailSendTool.Name, null, null, alice);

        ApprovalAuthority.For(alice, sendApproval, roomId, org).ShouldBe((true, true));
        ApprovalAuthority.For(bob, sendApproval, roomId, org).ShouldBe((false, false));
        ApprovalAuthority.MayYolo(alice, sendApproval, roomId, org).ShouldBeFalse();
        ApprovalAuthority.MayAlwaysAllow(alice, sendApproval, roomId, org).ShouldBeFalse();
        ApprovalAuthority.MayAllowForTurn(alice, sendApproval, roomId, org).ShouldBeFalse();

        // mail_draft has TurnKey + StandingKey -> only Alice can grant turn/standing/yolo.
        var draftApproval = MakeApproval(MailDraftTool.Name, "acc1:mail_draft", "acc1:mail_draft", alice);
        ApprovalAuthority.MayYolo(alice, draftApproval, roomId, org).ShouldBeTrue();
        ApprovalAuthority.MayAlwaysAllow(alice, draftApproval, roomId, org).ShouldBeTrue();
        ApprovalAuthority.MayAlwaysAllow(bob, draftApproval, roomId, org).ShouldBeFalse();
    }
}
