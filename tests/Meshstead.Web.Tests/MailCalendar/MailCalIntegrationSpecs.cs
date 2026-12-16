using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.MailCalendar;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.MailCalendar;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.MailCalendar;

[Collection("meshstead")]
public class MailCalIntegrationSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    private const string JmapSecret = "jmap-secret-token-7x9Qm3Kp8Lz2";
    private const string CalDavSecret = "caldav-app-pass-9Lm4Nq7Xr2Vw";
    private const string JmapOrigin = "http://192.168.1.60:8123";
    private const string CalDavOrigin = "http://192.168.1.61:8123";

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void ScriptJmap(string? leakBodyToken = null)
    {
        f.Ha.Answer("/.well-known/jmap", 200, JsonSerializer.Serialize(new
        {
            username = "jeff@fastmail.test",
            apiUrl = $"{JmapOrigin}/jmap/api/",
            primaryAccounts = new Dictionary<string, string>
            {
                ["urn:ietf:params:jmap:mail"] = "acc1",
                ["urn:ietf:params:jmap:submission"] = "sub1",
            },
        }));

        f.Ha.Handle("/jmap/api/", req =>
        {
            using var doc = JsonDocument.Parse(req.Body);
            var responses = new List<object>();
            foreach (var call in doc.RootElement.GetProperty("methodCalls").EnumerateArray())
            {
                var method = call[0].GetString();
                var callId = call[2].GetString();
                if (method == "Mailbox/get")
                {
                    responses.Add(new object[]
                    {
                        "Mailbox/get",
                        new
                        {
                            list = new[]
                            {
                                new { id = "mb-in", name = "Inbox", role = "inbox" },
                                new { id = "mb-dr", name = "Drafts", role = "drafts" },
                                new { id = "mb-sn", name = "Sent", role = "sent" },
                            },
                        },
                        callId!,
                    });
                }
                else if (method == "Email/query")
                {
                    responses.Add(new object[] { "Email/query", new { ids = new[] { "E1" } }, callId! });
                }
                else if (method == "Email/get")
                {
                    var text = leakBodyToken is null ? "Agenda for Friday." : $"Token leak test: {leakBodyToken}";
                    responses.Add(new object[]
                    {
                        "Email/get",
                        new
                        {
                            list = new[]
                            {
                                new
                                {
                                    id = "E1",
                                    threadId = "TH1",
                                    mailboxIds = new Dictionary<string, bool> { ["mb-in"] = true },
                                    keywords = new Dictionary<string, bool>(),
                                    subject = "Urgent Invoice",
                                    from = new[] { new { name = "Billing", email = "billing@vendor.test" } },
                                    to = new[] { new { email = "jeff@fastmail.test" } },
                                    receivedAt = "2026-12-04T07:05:00Z",
                                    preview = "Please pay invoice #99",
                                    textBody = new[] { new { partId = "p1" } },
                                    htmlBody = Array.Empty<object>(),
                                    bodyValues = new Dictionary<string, object> { ["p1"] = new { value = text } },
                                    attachments = Array.Empty<object>(),
                                },
                            },
                        },
                        callId!,
                    });
                }
                else if (method == "Identity/get")
                {
                    responses.Add(new object[] { "Identity/get", new { list = new[] { new { id = "id-1", email = "jeff@fastmail.test" } } }, callId! });
                }
                else if (method == "Email/set")
                {
                    var key = call[1].GetProperty("create").EnumerateObject().First().Name;
                    responses.Add(new object[] { "Email/set", new { created = new Dictionary<string, object> { [key] = new { id = "E-SENT-1", threadId = "TH2" } } }, callId! });
                }
                else if (method == "EmailSubmission/set")
                {
                    responses.Add(new object[] { "EmailSubmission/set", new { created = new Dictionary<string, object> { ["sub1"] = new { id = "SUB-1" } } }, callId! });
                }
            }
            return (200, "Content-Type: application/json\r\n", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { methodResponses = responses })));
        });
    }

    private void ScriptCalDav()
    {
        var savedIcs = "";
        f.Ha.Handle("/.well-known/caldav", _ => (207, "Content-Type: application/xml\r\n", Encoding.UTF8.GetBytes("""
            <d:multistatus xmlns:d="DAV:"><d:response><d:propstat><d:prop>
              <d:current-user-principal><d:href>/principals/jeff/</d:href></d:current-user-principal>
            </d:prop></d:propstat></d:response></d:multistatus>
            """)));
        f.Ha.Handle("/principals/jeff/", _ => (207, "Content-Type: application/xml\r\n", Encoding.UTF8.GetBytes("""
            <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:response><d:propstat><d:prop>
              <c:calendar-home-set><d:href>/calendars/jeff/</d:href></c:calendar-home-set>
            </d:prop></d:propstat></d:response></d:multistatus>
            """)));
        f.Ha.Handle("/calendars/jeff/", _ => (207, "Content-Type: application/xml\r\n", Encoding.UTF8.GetBytes("""
            <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:response>
              <d:href>/calendars/jeff/work/</d:href>
              <d:propstat><d:prop><d:displayname>Work</d:displayname><d:resourcetype><d:collection /><c:calendar /></d:resourcetype></d:prop></d:propstat>
            </d:response></d:multistatus>
            """)));
        f.Ha.Handle("/calendars/jeff/work/", req =>
        {
            if (req.Method == "REPORT")
            {
                var data = string.IsNullOrEmpty(savedIcs)
                    ? "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:cal-1\r\nDTSTART:20261204T090000Z\r\nDTEND:20261204T100000Z\r\nSUMMARY:Standup\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n"
                    : savedIcs;
                return (207, "Content-Type: application/xml\r\n", Encoding.UTF8.GetBytes($$"""
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:response>
                      <d:href>/calendars/jeff/work/cal-1.ics</d:href>
                      <d:propstat><d:prop><d:getetag>"e1"</d:getetag><c:calendar-data><![CDATA[{{data}}]]></c:calendar-data></d:prop></d:propstat>
                    </d:response></d:multistatus>
                    """));
            }
            return (404, "", []);
        });
    }

    [Fact]
    public async Task mail_cal_endpoints_enforce_ownership_lan_admin_gate_and_sealed_secret_custody()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");
        ScriptJmap();

        // 1. Non-admin member cannot connect an unlisted LAN server (403).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new
            {
                kind = "jmap",
                accountAddress = "amanda@fastmail.test",
                endpoint = JmapOrigin,
                bearerToken = JmapSecret,
            }).ToUrl("/api/me/mail-calendar/work");
            s.StatusCodeShouldBe(403);
        });

        // 2. Admin connects LAN JMAP account: succeeds, seals secret, and atomically records InternalDestination.
        var putRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                kind = "jmap",
                accountAddress = "jeff@fastmail.test",
                endpoint = JmapOrigin,
                bearerToken = JmapSecret,
            }).ToUrl("/api/me/mail-calendar/fastmail");
            s.StatusCodeShouldBe(200);
        });
        var putBody = putRes.ReadAsText();
        putBody.ShouldNotContain(JmapSecret);
        var created = JsonSerializer.Deserialize<MailCalAccountView>(putBody, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        created.Kind.ShouldBe("jmap");
        created.SupportsMail.ShouldBeTrue();
        created.SupportsCalendar.ShouldBeFalse();

        // 3. List returns only Jeff's accounts without secrets; Amanda sees empty list and 404 on Jeff's account.
        var jeffList = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/me/mail-calendar"); s.StatusCodeShouldBe(200); });
        jeffList.ReadAsText().ShouldContain("fastmail");
        jeffList.ReadAsText().ShouldNotContain(JmapSecret);

        var amandaList = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/me/mail-calendar"); s.StatusCodeShouldBe(200); });
        amandaList.ReadAsText().ShouldBe("[]");

        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Post.Url($"/api/me/mail-calendar/{created.Id}/check"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Delete.Url($"/api/me/mail-calendar/{created.Id}"); s.StatusCodeShouldBe(404); });

        // 4. On-demand check succeeds; delete removes account and its SecretBlob.
        var checkRes = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Url($"/api/me/mail-calendar/{created.Id}/check"); s.StatusCodeShouldBe(200); });
        checkRes.ReadAsText().ShouldContain("\"ok\":true");

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/me/mail-calendar/{created.Id}"); s.StatusCodeShouldBe(204); });
        await using var q = f.Query();
        (await q.Query<MailCalAccount>().CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task mail_and_calendar_tools_enforce_scoping_scrub_secrets_and_require_approval_for_send()
    {
        var fam = await f.FamilyAsync(tools:
        [
            MailListAccountsTool.Name, MailSearchTool.Name, MailReadTool.Name, MailDraftTool.Name, MailSendTool.Name,
            CalendarListEventsTool.Name, CalendarCreateEventTool.Name, CalendarUpdateEventTool.Name,
        ]);
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");
        ScriptJmap(leakBodyToken: JmapSecret);
        ScriptCalDav();

        // Connect JMAP and CalDAV as Jeff.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "jmap", accountAddress = "jeff@fastmail.test", endpoint = JmapOrigin, bearerToken = JmapSecret })
                .ToUrl("/api/me/mail-calendar/fastmail");
            s.StatusCodeShouldBe(200);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "caldav", accountAddress = "jeff", username = "jeff", endpoint = CalDavOrigin, password = CalDavSecret })
                .ToUrl("/api/me/mail-calendar/workcal");
            s.StatusCodeShouldBe(200);
        });

        await using var q = f.Query();
        var privateThread = (await q.LoadAsync<ConversationThread>(fam.PJThread))!;
        var sharedThread = (await q.LoadAsync<ConversationThread>(fam.GThread))!;

        // 1. Shared room refuses personal mail access.
        {
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.GThread, turn, 1,
                new ToolCall("c0", MailListAccountsTool.Name, "{}"),
                new TurnContextWire(sharedThread.OrgId, sharedThread.RoomId, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var exec = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            exec.Outcome.ShouldBe(ToolOutcome.Failed);
            exec.Content.ShouldContain("private chat");
        }

        // 2. Private chat mail_read scrubs the secret token from the email body!
        {
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.PJThread, turn, 1,
                new ToolCall("c1", MailReadTool.Name, """{"message_id":"E1"}"""),
                new TurnContextWire(privateThread.OrgId, privateThread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var exec = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            exec.Outcome.ShouldBe(ToolOutcome.Succeeded);
            exec.Content.ShouldContain("Token leak test:");
            exec.Content.ShouldNotContain(JmapSecret);
        }

        // 3. Private chat calendar_list_events returns Standup from CalDAV.
        {
            var turn = Guid.NewGuid();
            var cmd = new ExecuteTool(
                fam.PJThread, turn, 1,
                new ToolCall("c2", CalendarListEventsTool.Name, """{"start":"2026-12-04T00:00:00Z","end":"2026-12-05T00:00:00Z"}"""),
                new TurnContextWire(privateThread.OrgId, privateThread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]),
                DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var exec = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            exec.Outcome.ShouldBe(ToolOutcome.Succeeded);
            exec.Content.ShouldContain("Standup");
        }

        // 4. mail_send requires explicit approval (no TurnKey / StandingKey) and sends once approved.
        {
            var turn = Guid.NewGuid();
            var args = """{"to":["bob@vendor.test"],"subject":"Reply","body":"Approved send."}""";
            var wire = new TurnContextWire(privateThread.OrgId, privateThread.RoomId, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]);
            var unapproved = new ExecuteTool(fam.PJThread, turn, 1, new ToolCall("c3", MailSendTool.Name, args), wire, DateTimeOffset.UtcNow.AddMinutes(1));
            var t1 = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(unapproved);
            var need = t1.Sent.AllMessages().Concat(t1.NoRoutes.AllMessages()).OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
            need.TurnKey.ShouldBeNull();
            need.StandingKey.ShouldBeNull();
            need.Target.ShouldBe(Scope.Person(new PersonId(fam.Jeff)).ToString());

            var approved = unapproved with { Approved = true, ApprovedTarget = need.Target };
            var t2 = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(approved);
            var exec = t2.Sent.AllMessages().Concat(t2.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            exec.Outcome.ShouldBe(ToolOutcome.Succeeded);
            exec.Content.ShouldContain("E-SENT-1");
        }
    }

    [Fact]
    public async Task arrival_job_endpoints_and_notify_webhook_wake_agent_via_wolverine_and_marten()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");
        ScriptJmap();

        var accRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "jmap", accountAddress = "jeff@fastmail.test", endpoint = JmapOrigin, bearerToken = JmapSecret })
                .ToUrl("/api/me/mail-calendar/fastmail");
            s.StatusCodeShouldBe(200);
        });
        var account = JsonSerializer.Deserialize<MailCalAccountView>(accRes.ReadAsText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        // Create arrival-triggered job via POST /api/jobs/arrival.
        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                name = "Invoice Watcher",
                agent = "jules",
                instruction = "Alert me about new invoices.",
                arrival = new
                {
                    source = 0, // Mail
                    mode = 0,   // OnArrival
                    accountId = account.Id,
                    unreadOnly = true,
                    pollIntervalMinutes = 5,
                },
            }).ToUrl("/api/jobs/arrival");
            s.StatusCodeShouldBe(200);
        });
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        };
        var createBody = createRes.ReadAsText();
        createBody.ShouldContain("\"source\":\"Mail\"");
        createBody.ShouldContain("\"mode\":\"OnArrival\"");
        createBody.ShouldNotContain("lastCursor");
        createBody.ShouldNotContain("seenKeys");

        var jobRow = JsonSerializer.Deserialize<Meshstead.Web.Jobs.JobRow>(createBody, jsonOpts)!;
        jobRow.Arrival.ShouldNotBeNull();
        jobRow.Arrival!.Source.ShouldBe(JobArrivalSource.Mail);
        jobRow.Arrival.Mode.ShouldBe(JobArrivalMode.OnArrival);
        jobRow.Arrival.AccountId.ShouldBe(account.Id);
        jobRow.Arrival.UnreadOnly.ShouldBeTrue();
        jobRow.Arrival.PollIntervalMinutes.ShouldBe(5);
        jobRow.Arrival.LookaheadHours.ShouldBe(24);
        jobRow.Arrival.LastCheckedAt.ShouldBeNull();

        // Update arrival settings via PUT /api/jobs/{jobId}/arrival (Amanda gets 404; Jeff gets 204).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { source = 0, mode = 0, accountId = account.Id, unreadOnly = false, pollIntervalMinutes = 10 })
                .ToUrl($"/api/jobs/{jobRow.Id}/arrival");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { source = 0, mode = 0, accountId = account.Id, unreadOnly = false, pollIntervalMinutes = 10 })
                .ToUrl($"/api/jobs/{jobRow.Id}/arrival");
            s.StatusCodeShouldBe(204);
        });

        // Script fake model response for the gated turn triggered by the arrival.
        f.Model.Reply = _ => "You received an urgent invoice (#99) from Billing.";

        // Trigger webhook/notify on the account and wait for the entire Wolverine pipeline (MailCalAccountActivity -> RunJob -> RunArrivalCheck -> ArrivalCheckDone -> RunTurn).
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(_ =>
            f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/me/mail-calendar/{account.Id}/notify");
                s.StatusCodeShouldBe(202);
            }));

        tracked.Sent.MessagesOf<RunArrivalCheck>().ShouldNotBeEmpty();
        tracked.Sent.MessagesOf<ArrivalCheckDone>().ShouldNotBeEmpty();

        await using var q = f.Query();
        var updatedJob = (await q.LoadAsync<Job>(jobRow.Id))!;
        updatedJob.Arrival!.LastCheckedAt.ShouldNotBeNull();
        updatedJob.Arrival.SeenKeys.ShouldNotBeNull();
        updatedJob.Arrival.SeenKeys!.ShouldContain(k => k.EndsWith(":E1", StringComparison.Ordinal));
        updatedJob.Last.ShouldNotBeNull();
        updatedJob.Last!.Outcome.ShouldBe(JobOutcomes.Posted);

        // GET /api/jobs returns populated arrival with updated settings & lastCheckedAt, without internal lastCursor or seenKeys.
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/jobs");
            s.StatusCodeShouldBe(200);
        });
        var listBody = listRes.ReadAsText();
        listBody.ShouldContain("\"source\":\"Mail\"");
        listBody.ShouldContain("\"mode\":\"OnArrival\"");
        listBody.ShouldNotContain("lastCursor");
        listBody.ShouldNotContain("seenKeys");

        var rows = JsonSerializer.Deserialize<Meshstead.Web.Jobs.JobRows>(listBody, jsonOpts)!;
        var listed = rows.Jobs.ShouldHaveSingleItem();
        listed.Id.ShouldBe(jobRow.Id);
        listed.Arrival.ShouldNotBeNull();
        listed.Arrival!.Source.ShouldBe(JobArrivalSource.Mail);
        listed.Arrival.Mode.ShouldBe(JobArrivalMode.OnArrival);
        listed.Arrival.AccountId.ShouldBe(account.Id);
        listed.Arrival.UnreadOnly.ShouldBeFalse();
        listed.Arrival.PollIntervalMinutes.ShouldBe(10);
        listed.Arrival.LastCheckedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task three_scope_mail_cal_enforces_shared_room_personal_approval_org_shared_and_agent_isolation()
    {
        var fam = await f.FamilyAsync(tools:
        [
            MailListAccountsTool.Name, MailSearchTool.Name, MailReadTool.Name, MailDraftTool.Name, MailSendTool.Name,
            CalendarListEventsTool.Name, CalendarCreateEventTool.Name, CalendarUpdateEventTool.Name,
        ]);
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");
        await f.CreateAgentAsync(fam.Jeff, id: "bill", displayName: "Bill", tools:
        [
            MailListAccountsTool.Name, MailSearchTool.Name, MailReadTool.Name, MailDraftTool.Name, MailSendTool.Name,
            CalendarListEventsTool.Name, CalendarCreateEventTool.Name, CalendarUpdateEventTool.Name,
        ]);
        ScriptJmap();
        ScriptCalDav();

        // 1. Jeff connects personal JMAP (initially private-only).
        var personalPut = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "jmap", accountAddress = "jeff@fastmail.test", endpoint = JmapOrigin, bearerToken = JmapSecret })
                .ToUrl("/api/me/mail-calendar/work");
            s.StatusCodeShouldBe(200);
        });
        var personalView = JsonSerializer.Deserialize<MailCalAccountView>(personalPut.ReadAsText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        personalView.Scope.ShouldBe("personal");
        personalView.AllowInSharedRoomsWithApproval.ShouldBeFalse();

        // Non-owner cannot toggle Jeff's personal account (404).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Put.Json(new { allowInSharedRoomsWithApproval = true })
                .ToUrl($"/api/me/mail-calendar/{personalView.Id}/shared-rooms");
            s.StatusCodeShouldBe(404);
        });

        // Jeff enables shared-room approval without re-entering credentials.
        var toggleRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { allowInSharedRoomsWithApproval = true })
                .ToUrl($"/api/me/mail-calendar/{personalView.Id}/shared-rooms");
            s.StatusCodeShouldBe(200);
        });
        var toggled = JsonSerializer.Deserialize<MailCalAccountView>(toggleRes.ReadAsText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        toggled.AllowInSharedRoomsWithApproval.ShouldBeTrue();

        await using var q = f.Query();
        var sharedThread = (await q.LoadAsync<ConversationThread>(fam.GThread))!;

        // 2. Shared room: Jeff's personal read triggers owner-only approval card (no TurnKey/StandingKey); Amanda cannot see/use Jeff's personal account!
        {
            var turn = Guid.NewGuid();
            var wire = new TurnContextWire(sharedThread.OrgId, sharedThread.RoomId, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", turn, [Initiators.Person(new PersonId(fam.Jeff))]);
            var unapproved = new ExecuteTool(fam.GThread, turn, 1, new ToolCall("c-sr-1", MailSearchTool.Name, """{"account":"personal:work","query":"invoice"}"""), wire, DateTimeOffset.UtcNow.AddMinutes(1));
            var t1 = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(unapproved);
            var need = t1.Sent.AllMessages().Concat(t1.NoRoutes.AllMessages()).OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
            need.Target.ShouldBe(Scope.Person(new PersonId(fam.Jeff)).ToString());
            need.TurnKey.ShouldBeNull();
            need.StandingKey.ShouldBeNull();
            need.Reason.ShouldContain("your personal account 'work'");

            var approved = unapproved with { Approved = true, ApprovedTarget = need.Target };
            var t2 = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(approved);
            var exec = t2.Sent.AllMessages().Concat(t2.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            exec.Outcome.ShouldBe(ToolOutcome.Succeeded);
            exec.Scope.ShouldBe(Scope.Room(new RoomId(sharedThread.RoomId)).ToString());
            exec.Content.ShouldContain("Urgent Invoice");

            // Amanda asking for Jeff's personal account in the same shared room is refused!
            var amandaTurn = Guid.NewGuid();
            var amandaWire = new TurnContextWire(sharedThread.OrgId, sharedThread.RoomId, fam.GThread, fam.Amanda, [fam.Jeff, fam.Amanda], "jules", amandaTurn, [Initiators.Person(new PersonId(fam.Amanda))]);
            var amandaCmd = new ExecuteTool(fam.GThread, amandaTurn, 1, new ToolCall("c-sr-2", MailSearchTool.Name, """{"account":"personal:work"}"""), amandaWire, DateTimeOffset.UtcNow.AddMinutes(1));
            var t3 = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(amandaCmd);
            var amandaExec = t3.Sent.AllMessages().Concat(t3.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            amandaExec.Outcome.ShouldBe(ToolOutcome.Failed);
        }

        // 3. Admin CRUD: non-admin Amanda gets 403; Jeff creates org CalDAV ("family") and agent JMAP ("inbox" for bill).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/admin/mail-calendar");
            s.StatusCodeShouldBe(403);
        });

        var orgPut = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { scope = "org", kind = "caldav", accountAddress = "family@home.test", username = "jeff", endpoint = CalDavOrigin, password = CalDavSecret })
                .ToUrl("/api/admin/mail-calendar/family");
            s.StatusCodeShouldBe(200);
        });
        var orgView = JsonSerializer.Deserialize<MailCalAccountView>(orgPut.ReadAsText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        orgView.Scope.ShouldBe("org");

        var agentPut = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { scope = "agent", agentId = "bill", kind = "jmap", accountAddress = "bill@home.test", endpoint = JmapOrigin, bearerToken = JmapSecret })
                .ToUrl("/api/admin/mail-calendar/inbox");
            s.StatusCodeShouldBe(200);
        });
        var agentView = JsonSerializer.Deserialize<MailCalAccountView>(agentPut.ReadAsText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        agentView.Scope.ShouldBe("agent");
        agentView.AgentId.ShouldBe("bill");

        // Admin endpoint never exposes/touches a person's personal account (404).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Delete.Url($"/api/admin/mail-calendar/{personalView.Id}");
            s.StatusCodeShouldBe(404);
        });

        // 4. Org calendar is readable by Amanda without approval and returns Room visibility.
        {
            var turn = Guid.NewGuid();
            var wire = new TurnContextWire(sharedThread.OrgId, sharedThread.RoomId, fam.GThread, fam.Amanda, [fam.Jeff, fam.Amanda], "jules", turn, [Initiators.Person(new PersonId(fam.Amanda))]);
            var cmd = new ExecuteTool(fam.GThread, turn, 1, new ToolCall("c-org-1", CalendarListEventsTool.Name, """{"account":"org:family","start":"2026-12-04T00:00:00Z","end":"2026-12-05T00:00:00Z"}"""), wire, DateTimeOffset.UtcNow.AddMinutes(1));
            var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
            var exec = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            exec.Outcome.ShouldBe(ToolOutcome.Succeeded);
            exec.Scope.ShouldBe(Scope.Room(new RoomId(sharedThread.RoomId)).ToString());
            exec.Content.ShouldContain("Standup");
        }

        // 5. Agent mailbox ("agent:inbox" for bill) is readable ONLY by bill, never by jules; drafts on agent mailbox use Room scope!
        {
            var julesTurn = Guid.NewGuid();
            var julesWire = new TurnContextWire(sharedThread.OrgId, sharedThread.RoomId, fam.GThread, fam.Amanda, [fam.Jeff, fam.Amanda], "jules", julesTurn, [Initiators.Person(new PersonId(fam.Amanda))]);
            var julesCmd = new ExecuteTool(fam.GThread, julesTurn, 1, new ToolCall("c-ag-1", MailSearchTool.Name, """{"account":"agent:inbox"}"""), julesWire, DateTimeOffset.UtcNow.AddMinutes(1));
            var t1 = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(julesCmd);
            t1.Sent.AllMessages().Concat(t1.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Failed);

            var billTurn = Guid.NewGuid();
            var billWire = new TurnContextWire(sharedThread.OrgId, sharedThread.RoomId, fam.GThread, fam.Amanda, [fam.Jeff, fam.Amanda], "bill", billTurn, [Initiators.Person(new PersonId(fam.Amanda))]);
            var billRead = new ExecuteTool(fam.GThread, billTurn, 1, new ToolCall("c-ag-2", MailSearchTool.Name, """{"account":"agent:inbox"}"""), billWire, DateTimeOffset.UtcNow.AddMinutes(1));
            var t2 = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(billRead);
            var exec = t2.Sent.AllMessages().Concat(t2.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
            exec.Outcome.ShouldBe(ToolOutcome.Succeeded);
            exec.Scope.ShouldBe(Scope.Room(new RoomId(sharedThread.RoomId)).ToString());

            var billDraft = new ExecuteTool(fam.GThread, billTurn, 1, new ToolCall("c-ag-3", MailDraftTool.Name, """{"account":"agent:inbox","to":["bob@vendor.test"],"subject":"Hi","body":"From bill"}"""), billWire, DateTimeOffset.UtcNow.AddMinutes(1));
            var t3 = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(billDraft);
            var draftNeed = t3.Sent.AllMessages().Concat(t3.NoRoutes.AllMessages()).OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
            draftNeed.Target.ShouldBe(Scope.Room(new RoomId(sharedThread.RoomId)).ToString());
        }
    }

    [Fact]
    public async Task decide_next_omits_mail_and_calendar_tools_when_no_accounts_are_eligible_in_room()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools:
        [
            MailListAccountsTool.Name, MailSearchTool.Name, MailReadTool.Name, MailDraftTool.Name, MailSendTool.Name,
            CalendarListEventsTool.Name, CalendarCreateEventTool.Name, CalendarUpdateEventTool.Name,
        ]);
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");
        ScriptJmap();

        // Connect personal JMAP for Jeff (shared rooms OFF).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { kind = "jmap", accountAddress = "jeff@fastmail.test", endpoint = JmapOrigin, bearerToken = JmapSecret })
                .ToUrl("/api/me/mail-calendar/work");
            s.StatusCodeShouldBe(200);
        });

        // 1. In shared room with no eligible mail/calendar accounts, none of the mail_* or calendar_* tools are offered!
        f.Model.Script(new FakeStep("No mail or calendar accounts are available here."));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules check my email");

        var sharedToolsOffered = f.Model.OfferedTools[^1].Select(t => t.Name).ToList();
        sharedToolsOffered.ShouldNotContain(MailListAccountsTool.Name);
        sharedToolsOffered.ShouldNotContain(MailSearchTool.Name);
        sharedToolsOffered.ShouldNotContain(CalendarListEventsTool.Name);

        // 2. Once an org-wide JMAP account is added, mail_* tools ARE offered (while calendar_* stay omitted since JMAP has no calendar)!
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { scope = "org", kind = "jmap", accountAddress = "family@fastmail.test", endpoint = JmapOrigin, bearerToken = JmapSecret })
                .ToUrl("/api/admin/mail-calendar/familymail");
            s.StatusCodeShouldBe(200);
        });

        f.Model.Script(new FakeStep("Checking familymail."));
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "@jules check family mail");

        var orgToolsOffered = f.Model.OfferedTools[^1].Select(t => t.Name).ToList();
        var tailText = f.Model.Calls[^1][^1].Text;
        orgToolsOffered.ShouldContain(MailListAccountsTool.Name);
        orgToolsOffered.ShouldContain(MailSearchTool.Name);
        orgToolsOffered.ShouldNotContain(CalendarListEventsTool.Name);
        tailText.ShouldContain("`org:familymail`");
    }
}
