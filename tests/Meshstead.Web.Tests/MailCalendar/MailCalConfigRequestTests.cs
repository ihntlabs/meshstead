using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.MailCalendar;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Lifecycle;
using Meshstead.Web.MailCalendar;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.MailCalendar;

[Collection("meshstead")]
public class MailCalConfigRequestTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static TurnContextWire PrivateCtx(Guid orgId, Guid personId, Guid threadId, string agent = "jules") =>
        new(
            orgId,
            Room.PrivateRoomId(new PersonId(personId), new AgentId(agent)),
            threadId,
            personId,
            [personId],
            agent,
            Guid.NewGuid(),
            InitiatedBy: [Initiators.Person(new PersonId(personId))]);

    /// <summary>Spins up a tiny loopback fake IMAP server and wires <see cref="MeshsteadFixture.MailCalTcpOverride"/> to it.</summary>
    private sealed class FakeImapServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public List<(string Host, int Port, bool UseTls)> Connections { get; } = [];
        public Func<string, (bool Ok, string Message)> OnLogin { get; set; } = _ => (true, "LOGIN completed");

        public FakeImapServer(MeshsteadFixture fixture)
        {
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            fixture.MailCalTcpOverride = async (host, reqPort, useTls, _, ct) =>
            {
                Connections.Add((host, reqPort, useTls));
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, ct);
                return client.GetStream();
            };

            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);

                    async Task SendAsync(string line)
                    {
                        var bytes = Encoding.UTF8.GetBytes(line);
                        await stream.WriteAsync(bytes, _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                    }

                    await SendAsync("* OK IMAP4rev1 ready\r\n");
                    while (!_cts.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(_cts.Token);
                        if (line is null) break;
                        var sp = line.IndexOf(' ');
                        if (sp <= 0) continue;
                        var tag = line[..sp];
                        var cmd = line[(sp + 1)..];
                        if (cmd.StartsWith("LOGIN ", StringComparison.OrdinalIgnoreCase))
                        {
                            var (ok, msg) = OnLogin(cmd);
                            await SendAsync(ok ? $"{tag} OK {msg}\r\n" : $"{tag} NO {msg}\r\n");
                        }
                        else if (cmd.StartsWith("LOGOUT", StringComparison.OrdinalIgnoreCase))
                        {
                            await SendAsync("* BYE logging out\r\n");
                            await SendAsync($"{tag} OK LOGOUT completed\r\n");
                            break;
                        }
                        else
                        {
                            await SendAsync($"{tag} OK done\r\n");
                        }
                    }
                    client.Dispose();
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try { await _loop; } catch { /* shutdown */ }
            _cts.Dispose();
        }
    }

    private static void ScriptCalDavOk(MeshsteadFixture fixture, List<Uri> requestedUris)
    {
        fixture.MailCalHttpOverride = (req, _) =>
        {
            requestedUris.Add(req.RequestUri!);
            var path = req.RequestUri!.AbsolutePath;
            string xml;
            if (path is "/" or "/dav/")
            {
                xml = """
                    <?xml version="1.0" encoding="utf-8"?>
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                      <d:response>
                        <d:href>/</d:href>
                        <d:propstat>
                          <d:prop>
                            <d:current-user-principal><d:href>/principals/alice/</d:href></d:current-user-principal>
                          </d:prop>
                          <d:status>HTTP/1.1 200 OK</d:status>
                        </d:propstat>
                      </d:response>
                    </d:multistatus>
                    """;
            }
            else if (path.StartsWith("/principals/", StringComparison.Ordinal))
            {
                xml = """
                    <?xml version="1.0" encoding="utf-8"?>
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                      <d:response>
                        <d:href>/principals/alice/</d:href>
                        <d:propstat>
                          <d:prop>
                            <c:calendar-home-set><d:href>/calendars/alice/</d:href></c:calendar-home-set>
                          </d:prop>
                          <d:status>HTTP/1.1 200 OK</d:status>
                        </d:propstat>
                      </d:response>
                    </d:multistatus>
                    """;
            }
            else
            {
                xml = """
                    <?xml version="1.0" encoding="utf-8"?>
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                      <d:response>
                        <d:href>/calendars/alice/default/</d:href>
                        <d:propstat>
                          <d:prop>
                            <d:displayname>Personal</d:displayname>
                            <d:resourcetype><d:collection /><c:calendar /></d:resourcetype>
                          </d:prop>
                          <d:status>HTTP/1.1 200 OK</d:status>
                        </d:propstat>
                      </d:response>
                    </d:multistatus>
                    """;
            }

            var resp = new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml"),
            };
            return Task.FromResult(resp);
        };
    }

    [Fact]
    public async Task private_1on1_only_refuses_shared_rooms_jobs_webhooks_subagents_and_non_speaker()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var sharedRoom = await f.CreateSharedRoomAsync(fam.Jeff, "Family Room", [fam.Amanda], ["jules"]);
        var sharedThread = await f.StartThreadAsync(fam.Jeff, sharedRoom);
        var amandaPrivate = await f.PrivateRoomAsync(fam.Amanda);
        var amandaThread = await f.StartThreadAsync(fam.Amanda, amandaPrivate);

        const string validArgs = """{"target":"fastmail","description":"Connect Fastmail"}""";

        // 1. Shared room: REFUSED
        var sharedCtx = new TurnContextWire(orgId, sharedRoom, sharedThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", Guid.NewGuid(),
            InitiatedBy: [Initiators.Person(new PersonId(fam.Jeff))]);
        var sharedExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(sharedThread, sharedCtx.Turn, 1, new ToolCall("c1", RequestMailCalConfigTool.Name, validArgs), sharedCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        sharedExec.Outcome.ShouldBe(ToolOutcome.Failed);
        sharedExec.Content.ShouldContain("private 1:1");

        // 2. Scheduled job initiator in private 1:1 room: REFUSED
        var jobCtx = new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", Guid.NewGuid(),
            InitiatedBy: [Initiators.Job(Guid.NewGuid())]);
        var jobExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, jobCtx.Turn, 1, new ToolCall("c2", RequestMailCalConfigTool.Name, validArgs), jobCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        jobExec.Outcome.ShouldBe(ToolOutcome.Failed);
        jobExec.Content.ShouldContain("interactive turn");

        // 3. Subagent initiator in private 1:1 room: REFUSED
        var subagentCtx = new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", Guid.NewGuid(),
            InitiatedBy: [Initiators.Subagent(Guid.NewGuid())]);
        var subExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, subagentCtx.Turn, 1, new ToolCall("c3", RequestMailCalConfigTool.Name, validArgs), subagentCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        subExec.Outcome.ShouldBe(ToolOutcome.Failed);
        subExec.Content.ShouldContain("interactive turn");

        // 4. Non-speaker initiator (Amanda initiating Jeff's turn): REFUSED
        var nonSpeakerCtx = new TurnContextWire(orgId, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", Guid.NewGuid(),
            InitiatedBy: [Initiators.Person(new PersonId(fam.Amanda))]);
        var nonSpeakerExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, nonSpeakerCtx.Turn, 1, new ToolCall("c4", RequestMailCalConfigTool.Name, validArgs), nonSpeakerCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        nonSpeakerExec.Outcome.ShouldBe(ToolOutcome.Failed);

        // 5. Regular non-admin member (Amanda) in her OWN private 1:1 room: SUCCEEDS!
        var amandaCtx = PrivateCtx(orgId, fam.Amanda, amandaThread);
        var okSession = await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(amandaThread, amandaCtx.Turn, 1, new ToolCall("c5", RequestMailCalConfigTool.Name, validArgs), amandaCtx, DateTimeOffset.UtcNow.AddMinutes(5)));
        var okExec = okSession.Sent.SingleMessage<ToolExecuted>();
        okExec.Outcome.ShouldBe(ToolOutcome.Succeeded);
        okExec.Content.ShouldContain("tests the connection live before saving");
        okExec.Content.ShouldContain("secret-free confirmation");

        var reqId = Guid.Parse(JsonDocument.Parse(okExec.Content).RootElement.GetProperty("mail_cal_config_request_id").GetString()!);

        // Even an org admin (Jeff) CANNOT see, submit, or cancel Amanda's personal mail/cal card!
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{amandaThread}/mail-cal-config-requests");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new SubmitMailCalConfigRequest(AccountAddress: "amanda@fastmail.com", Password: "secret"))
                .ToUrl($"/api/threads/{amandaThread}/mail-cal-config-requests/{reqId}/submit");
            s.StatusCodeShouldBe(404);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{amandaThread}/mail-cal-config-requests/{reqId}/cancel");
            s.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task refuses_secret_parameters_preset_phishing_and_ssrf_hosts()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var amandaPrivate = await f.PrivateRoomAsync(fam.Amanda);
        var amandaThread = await f.StartThreadAsync(fam.Amanda, amandaPrivate);
        var jeffCtx = PrivateCtx(orgId, fam.Jeff, fam.PJThread);
        var amandaCtx = PrivateCtx(orgId, fam.Amanda, amandaThread);

        // 1. Forbidden secret parameters refused by tool
        foreach (var secretKey in new[] { "password", "app_password", "token", "secret", "api_key" })
        {
            var args = $$"""{"target":"fastmail","{{secretKey}}":"hunter2-secret-value"}""";
            var exec = (await f.Host.InvokeMessageAndWaitAsync(
                new ExecuteTool(fam.PJThread, jeffCtx.Turn, 1, new ToolCall($"sec-{secretKey}", RequestMailCalConfigTool.Name, args), jeffCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
                .Sent.SingleMessage<ToolExecuted>();
            exec.Outcome.ShouldBe(ToolOutcome.Failed);
            exec.Content.ShouldContain(secretKey);
        }

        // 2. Preset phishing refusal on tool call (overriding Fastmail or iCloud endpoints)
        var phishTool = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, jeffCtx.Turn, 1,
                new ToolCall("phish-1", RequestMailCalConfigTool.Name, """{"target":"fastmail","imap_endpoint":"imap.evil.test:993"}"""),
                jeffCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        phishTool.Outcome.ShouldBe(ToolOutcome.Failed);
        phishTool.Content.ShouldContain("pinned hosted preset");

        var phishIcloud = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, jeffCtx.Turn, 1,
                new ToolCall("phish-2", RequestMailCalConfigTool.Name, """{"target":"caldav","preset":"icloud","caldav_url":"https://evil.test/"}"""),
                jeffCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        phishIcloud.Outcome.ShouldBe(ToolOutcome.Failed);
        phishIcloud.Content.ShouldContain("pinned hosted preset");

        // 3. SSRF refusal on tool call (loopback, metadata, non-admin LAN)
        foreach (var badImap in new[] { "127.0.0.1:993", "localhost:993", "169.254.169.254:993", "metadata.google.internal:993" })
        {
            var exec = (await f.Host.InvokeMessageAndWaitAsync(
                new ExecuteTool(fam.PJThread, jeffCtx.Turn, 1,
                    new ToolCall($"ssrf-{badImap}", RequestMailCalConfigTool.Name, $$"""{"target":"imap_smtp","preset":"custom","imap_endpoint":"{{badImap}}"}"""),
                    jeffCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
                .Sent.SingleMessage<ToolExecuted>();
            exec.Outcome.ShouldBe(ToolOutcome.Failed);
        }

        var ssrfCalDav = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, jeffCtx.Turn, 1,
                new ToolCall("ssrf-cal", RequestMailCalConfigTool.Name, """{"target":"caldav","preset":"custom","caldav_url":"http://169.254.169.254"}"""),
                jeffCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        ssrfCalDav.Outcome.ShouldBe(ToolOutcome.Failed);

        // Non-admin member cannot target an unapproved RFC1918 LAN host on submit (403)
        var customCardExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(amandaThread, amandaCtx.Turn, 1,
                new ToolCall("custom-1", RequestMailCalConfigTool.Name, """{"target":"imap_smtp","preset":"custom"}"""),
                amandaCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        customCardExec.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var customId = Guid.Parse(JsonDocument.Parse(customCardExec.Content).RootElement.GetProperty("mail_cal_config_request_id").GetString()!);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new SubmitMailCalConfigRequest(
                    AccountAddress: "amanda@lan.local",
                    Password: "pw-lan-secret-123",
                    ImapEndpoint: "192.168.1.50:993"))
                .ToUrl($"/api/threads/{amandaThread}/mail-cal-config-requests/{customId}/submit");
            s.StatusCodeShouldBe(403);
        });

        // Loopback SSRF on submit -> 400 BadRequest
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new SubmitMailCalConfigRequest(
                    AccountAddress: "amanda@example.com",
                    Password: "pw-loopback-secret-123",
                    ImapEndpoint: "127.0.0.1:993"))
                .ToUrl($"/api/threads/{amandaThread}/mail-cal-config-requests/{customId}/submit");
            s.StatusCodeShouldBe(400);
        });

        // 4. Preset phishing refusal on submit endpoint too!
        var fmExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(amandaThread, amandaCtx.Turn, 1,
                new ToolCall("fm-1", RequestMailCalConfigTool.Name, """{"target":"fastmail"}"""),
                amandaCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        var fmId = Guid.Parse(JsonDocument.Parse(fmExec.Content).RootElement.GetProperty("mail_cal_config_request_id").GetString()!);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new SubmitMailCalConfigRequest(
                    AccountAddress: "amanda@fastmail.com",
                    Password: "fm-app-password-xyz",
                    ImapEndpoint: "imap.evil.attacker.test:993"))
                .ToUrl($"/api/threads/{amandaThread}/mail-cal-config-requests/{fmId}/submit");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task live_verify_failure_saves_nothing_and_scrubs_password_from_error()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var jeffCtx = PrivateCtx(orgId, fam.Jeff, fam.PJThread);

        var exec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(fam.PJThread, jeffCtx.Turn, 1,
                new ToolCall("fm-fail", RequestMailCalConfigTool.Name, """{"target":"fastmail"}"""),
                jeffCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        exec.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var reqId = Guid.Parse(JsonDocument.Parse(exec.Content).RootElement.GetProperty("mail_cal_config_request_id").GetString()!);

        const string secretPassword = "fm-super-secret-app-pw-99887766";
        await using var fakeImap = new FakeImapServer(f)
        {
            // Simulate a leaky upstream error that echoes back the raw password
            OnLogin = _ => (false, $"Authentication failed for password {secretPassword}"),
        };

        // Also simulate exception path with password embedded
        f.MailCalTcpOverride = (_, _, _, _, _) =>
            throw new MailCalProviderException($"Bad credentials for token {secretPassword}");

        var failRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new SubmitMailCalConfigRequest(
                    AccountAddress: "jeff@fastmail.com",
                    Password: secretPassword,
                    ConnectCalDav: true,
                    MailAccessMode: "draft_only"))
                .ToUrl($"/api/threads/{fam.PJThread}/mail-cal-config-requests/{reqId}/submit");
            s.StatusCodeShouldBe(400);
        });

        var body = failRes.ReadAsText();
        body.ShouldNotContain(secretPassword);

        // Zero MailCalAccount saved, and request stays Pending
        await using var scope = f.Host.Services.CreateAsyncScope();
        var accountStore = scope.ServiceProvider.GetRequiredService<MailCalAccountStore>();
        var accounts = await accountStore.ListAsync(new OrgId(orgId), new PersonId(fam.Jeff), CancellationToken.None);
        accounts.ShouldBeEmpty();

        var configStore = scope.ServiceProvider.GetRequiredService<MailCalConfigRequestStore>();
        var storedReq = await configStore.FindByIdAsync(reqId, CancellationToken.None);
        storedReq.ShouldNotBeNull();
        storedReq.Status.ShouldBe(MailCalConfigRequestStatus.Pending);
    }

    [Fact]
    public async Task fastmail_single_submit_connects_imap_smtp_and_caldav_posts_secret_free_confirmation_and_supports_cancel_and_erase()
    {
        var fam = await f.FamilyAsync();
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var amandaPrivate = await f.PrivateRoomAsync(fam.Amanda);
        var amandaThread = await f.StartThreadAsync(fam.Amanda, amandaPrivate);
        var amandaCtx = PrivateCtx(orgId, fam.Amanda, amandaThread);

        var exec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(amandaThread, amandaCtx.Turn, 1,
                new ToolCall("fm-ok", RequestMailCalConfigTool.Name,
                    """{"target":"fastmail","account_address":"amanda@fastmail.com","mail_access_mode":"draft_only"}"""),
                amandaCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        exec.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var reqId = Guid.Parse(JsonDocument.Parse(exec.Content).RootElement.GetProperty("mail_cal_config_request_id").GetString()!);

        // GET returns the pending card with pinned Fastmail metadata and zero secrets
        var listBefore = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{amandaThread}/mail-cal-config-requests");
            s.StatusCodeShouldBeOk();
        });
        var cards = listBefore.ReadAsJson<List<MailCalConfigRequestView>>();
        cards.ShouldNotBeNull();
        cards.Count.ShouldBe(1);
        cards[0].Title.ShouldBe("Connect Fastmail (Mail & Calendar)");
        cards[0].IsPinnedPreset.ShouldBeTrue();
        cards[0].OfferCalDav.ShouldBeTrue();
        cards[0].ImapEndpoint.ShouldBe("imap.fastmail.com:993");
        cards[0].SmtpEndpoint.ShouldBe("smtp.fastmail.com:465");
        cards[0].CalDavUrl.ShouldBe("https://caldav.fastmail.com/");
        cards[0].CanSubmit.ShouldBeTrue();
        cards[0].CanCancel.ShouldBeTrue();

        const string appPassword = "fm-live-app-password-44556677";
        var calDavUris = new List<Uri>();
        await using var fakeImap = new FakeImapServer(f);
        ScriptCalDavOk(f, calDavUris);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new SubmitMailCalConfigRequest(
                    Label: "fastmail",
                    AccountAddress: "amanda@fastmail.com",
                    Password: appPassword,
                    ConnectCalDav: true,
                    MailAccessMode: "draft_only"))
                .ToUrl($"/api/threads/{amandaThread}/mail-cal-config-requests/{reqId}/submit");
            s.StatusCodeShouldBe(204);
        });

        // Verify both live probes ran against pinned Fastmail endpoints!
        fakeImap.Connections.ShouldContain(c => c.Host == "imap.fastmail.com" && c.Port == 993 && c.UseTls);
        calDavUris.ShouldContain(u => u.Host == "caldav.fastmail.com");

        // Verify BOTH personal accounts were saved encrypted in MailCalAccountStore!
        await using var scope = f.Host.Services.CreateAsyncScope();
        var accountStore = scope.ServiceProvider.GetRequiredService<MailCalAccountStore>();
        var savedAccounts = await accountStore.ListAsync(new OrgId(orgId), new PersonId(fam.Amanda), CancellationToken.None);
        savedAccounts.Count.ShouldBe(2);

        var mailAcct = savedAccounts.Single(a => a.Kind == MailCalAccountKind.Imap);
        mailAcct.NormalizedLabel.ShouldBe("fastmail");
        mailAcct.Endpoint.ShouldBe("imap.fastmail.com:993");
        mailAcct.SmtpEndpoint.ShouldBe("smtp.fastmail.com:465");
        mailAcct.MailAccessMode.ShouldBe(MailAccessMode.DraftOnly);
        mailAcct.SupportsMail.ShouldBeTrue();
        (await accountStore.OpenSecretAsync(mailAcct, CancellationToken.None))!.Password.ShouldBe(appPassword);

        var calAcct = savedAccounts.Single(a => a.Kind == MailCalAccountKind.CalDav);
        calAcct.NormalizedLabel.ShouldBe("fastmail-calendar");
        calAcct.Endpoint.ShouldBe("https://caldav.fastmail.com:443");
        calAcct.SupportsCalendar.ShouldBeTrue();
        (await accountStore.OpenSecretAsync(calAcct, CancellationToken.None))!.Password.ShouldBe(appPassword);

        // Verify zero secret leakage in MailCalConfigRequest, GET view, and posted thread confirmation!
        var listAfter = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{amandaThread}/mail-cal-config-requests");
            s.StatusCodeShouldBeOk();
        });
        listAfter.ReadAsText().ShouldNotContain(appPassword);
        var updatedCards = listAfter.ReadAsJson<List<MailCalConfigRequestView>>()!;
        updatedCards[0].Status.ShouldBe("submitted");
        updatedCards[0].CanSubmit.ShouldBeFalse();
        updatedCards[0].CanCancel.ShouldBeFalse();

        await using (var q = f.Query())
        {
            var messages = await q.Query<MessageRecord>().Where(m => m.ThreadId == amandaThread).ToListAsync();
            messages.ShouldContain(m => m.Text.Contains("Connected Fastmail mail", StringComparison.Ordinal)
                && m.Text.Contains("CalDAV calendar", StringComparison.Ordinal)
                && m.Text.Contains("amanda@fastmail.com", StringComparison.Ordinal));
            foreach (var msg in messages)
                msg.Text.ShouldNotContain(appPassword);
        }

        // Submitting or cancelling an already-resolved card returns 409 Conflict
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/threads/{amandaThread}/mail-cal-config-requests/{reqId}/cancel");
            s.StatusCodeShouldBe(409);
        });

        // Cancel flow on a second pending card + ThreadEraser cleanup
        var cancelExec = (await f.Host.InvokeMessageAndWaitAsync(
            new ExecuteTool(amandaThread, amandaCtx.Turn, 1,
                new ToolCall("fm-cancel", RequestMailCalConfigTool.Name, """{"target":"caldav","preset":"icloud"}"""),
                amandaCtx, DateTimeOffset.UtcNow.AddMinutes(5))))
            .Sent.SingleMessage<ToolExecuted>();
        var cancelId = Guid.Parse(JsonDocument.Parse(cancelExec.Content).RootElement.GetProperty("mail_cal_config_request_id").GetString()!);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/threads/{amandaThread}/mail-cal-config-requests/{cancelId}/cancel");
            s.StatusCodeShouldBe(204);
        });

        var configStore = scope.ServiceProvider.GetRequiredService<MailCalConfigRequestStore>();
        (await configStore.FindByIdAsync(cancelId, CancellationToken.None))!.Status.ShouldBe(MailCalConfigRequestStatus.Cancelled);

        // ThreadEraser removes all MailCalConfigRequest documents for the thread
        var eraser = scope.ServiceProvider.GetRequiredService<ThreadEraser>();
        await using (var s = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            await eraser.EraseAsync(s, amandaThread, CancellationToken.None);
            await s.SaveChangesAsync();
        }
        (await configStore.FindByIdAsync(reqId, CancellationToken.None)).ShouldBeNull();
        (await configStore.FindByIdAsync(cancelId, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task decide_next_auto_offers_request_mail_calendar_config_in_private_1on1_with_zero_accounts_and_hides_in_shared_rooms()
    {
        // Tick mail_search on jules (without explicitly ticking request_mail_calendar_config)
        var fam = await f.FamilyAsync(provider: "fake", tools: [MailSearchTool.Name]);
        await f.EnablePluginsAsync(fam.Jeff, "mail_calendar");

        // 1. Private 1:1 interactive turn with ZERO connected accounts -> request_mail_calendar_config IS offered!
        f.Model.Script(new FakeStep("Happy to help connect your mail!"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Help me connect my Fastmail account");
        var privateToolNames = f.Model.OfferedTools[^1].Select(t => t.Name).ToList();
        privateToolNames.ShouldContain(RequestMailCalConfigTool.Name);
        privateToolNames.ShouldNotContain(MailSearchTool.Name); // still hidden because 0 accounts connected

        // 2. Shared room turn -> request_mail_calendar_config is HIDDEN!
        f.Model.Script(new FakeStep("Connect your mail in a private chat with me."));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules help me connect my Fastmail");
        var sharedToolNames = f.Model.OfferedTools[^1].Select(t => t.Name).ToList();
        sharedToolNames.ShouldNotContain(RequestMailCalConfigTool.Name);
    }
}
