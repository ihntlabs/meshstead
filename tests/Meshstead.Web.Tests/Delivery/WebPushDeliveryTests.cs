using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Meshstead.Delivery;
using Meshstead.Identity;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Web.Delivery;
using Meshstead.Web.Jobs;
using Meshstead.Web.Tests.Api;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Delivery;

[Collection("meshstead")]
public class WebPushDeliveryTests(MeshsteadFixture f) : IAsyncLifetime
{
    private const string ValidEndpointA = "https://fcm.googleapis.com/fcm/send/device-a";
    private const string ValidEndpointB = "https://updates.push.services.mozilla.com/wpush/v2/device-b";
    private const string DummyP256dh = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8";
    private const string DummyAuth = "tBHItJI5svbpez7KI4CCXg";

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task EnsureLoginAsync(Guid personId, string userName)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<MeshsteadUser>>();
        if (await users.FindByIdAsync(personId.ToString()) is not null) return;
        var user = new MeshsteadUser { Id = personId, PersonId = personId, UserName = userName };
        (await users.CreateAsync(user, "correct horse battery")).Succeeded.ShouldBeTrue();
    }

    private async Task<PushDeviceView> RegisterDeviceAsync(Guid personId, string endpoint = ValidEndpointA, string label = "Chrome on Linux")
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(personId);
            s.Post.Json(new { endpoint, p256dh = DummyP256dh, auth = DummyAuth, label }).ToUrl("/api/me/push/devices");
            s.StatusCodeShouldBe(200);
        });
        return (await r.ReadAsJsonAsync<PushDeviceView>())!;
    }

    [Fact]
    public async Task a_push_goes_only_to_someone_who_may_see_the_chat()
    {
        var fam = await f.FamilyAsync();
        await EnsureLoginAsync(fam.Jeff, "jeff");
        await EnsureLoginAsync(fam.Amanda, "amanda");
        await RegisterDeviceAsync(fam.Jeff, ValidEndpointA, "Jeff Phone");
        await RegisterDeviceAsync(fam.Amanda, ValidEndpointB, "Amanda Phone");

        // Post as Amanda first so an AgentReply message exists for her, then remove her before delivery runs
        // (and verify normal posting in shared room after removal never pushes to a removed member).
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people");
                    s.StatusCodeShouldBe(204);
                });
            }));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules say hello");
        var agentMsg = (await f.AgentMessagesAsync(fam.GThread)).Single();

        // Even if a delivery request were queued for removed Amanda against that thread/message, RequestDeliveryHandler drops it.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new RequestDelivery(agentMsg.OrgId, fam.Amanda, agentMsg.RoomId, agentMsg.ThreadId, $"msg-leak:{agentMsg.Id:N}",
                DeliveryKind.AgentReply, MessageId: agentMsg.Id, TurnId: agentMsg.TurnId));

        f.WebPush.Sent.ShouldContain(p => p.PersonId == fam.Jeff);
        f.WebPush.Sent.ShouldNotContain(p => p.PersonId == fam.Amanda);
    }

    [Theory]
    [InlineData("http://fcm.googleapis.com/fcm/send/insecure")]
    [InlineData("https://evil.example.com/push")]
    [InlineData("https://fcm.googleapis.com:8443/fcm/send/port")]
    [InlineData("https://127.0.0.1/fcm/send/loopback")]
    public async Task an_endpoint_outside_the_push_services_is_refused(string badEndpoint)
    {
        var setup = await f.SetupOrgAsync("Jeff");
        await EnsureLoginAsync(setup.PersonId, "jeff");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { endpoint = badEndpoint, p256dh = DummyP256dh, auth = DummyAuth, label = "Bad" }).ToUrl("/api/me/push/devices");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task a_device_from_before_a_password_change_elsewhere_gets_nothing()
    {
        var fam = await f.FamilyAsync();
        await EnsureLoginAsync(fam.Jeff, "jeff");
        var registered = await RegisterDeviceAsync(fam.Jeff, ValidEndpointA, "Old Browser");

        // Changing password rotates Identity's SecurityStamp everywhere else.
        await f.Host.Scenario(s =>
        {
            s.ConfigureHttpContext(c => c.Connection.RemoteIpAddress = TestAddresses.Next());
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { currentPassword = "correct horse battery", newPassword = "brand new battery staple" }).ToUrl("/api/me/password");
            s.StatusCodeShouldBe(204);
        });

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello after password change");

        f.WebPush.Sent.ShouldBeEmpty();
        await using var q = f.Query();
        (await q.LoadAsync<PushDevice>(registered.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task a_browser_signed_in_as_someone_else_drops_the_first_persons_device()
    {
        var fam = await f.FamilyAsync();
        await EnsureLoginAsync(fam.Jeff, "jeff");
        await EnsureLoginAsync(fam.Amanda, "amanda");

        var jeffDevice = await RegisterDeviceAsync(fam.Jeff, ValidEndpointA, "Shared Tablet");

        // Amanda signs in on the same browser and syncs its existing subscription.
        var syncResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { endpoint = ValidEndpointA }).ToUrl("/api/me/push/devices/sync");
            s.StatusCodeShouldBe(200);
        });
        var sync = (await syncResp.ReadAsJsonAsync<SyncPushDeviceResponse>())!;
        sync.Status.ShouldBe("other-person");

        await using (var q = f.Query())
            (await q.LoadAsync<PushDevice>(jeffDevice.Id)).ShouldBeNull();

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "should not go to Amanda's browser");
        f.WebPush.Sent.ShouldBeEmpty();

        // Also if Amanda subscribes with the same endpoint, Jeff's ownership is replaced by Amanda's.
        await RegisterDeviceAsync(fam.Jeff, ValidEndpointB, "Jeff Browser");
        await RegisterDeviceAsync(fam.Amanda, ValidEndpointB, "Amanda Now");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "private to jeff");
        f.WebPush.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_redelivered_post_pushes_once()
    {
        var fam = await f.FamilyAsync();
        await EnsureLoginAsync(fam.Jeff, "jeff");
        await RegisterDeviceAsync(fam.Jeff, ValidEndpointA, "Phone");

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "once please");
        f.WebPush.Sent.Count.ShouldBe(1);

        var agentMsg = (await f.AgentMessagesAsync(fam.PJThread)).Single();
        var duplicate = new RequestDelivery(
            agentMsg.OrgId,
            fam.Jeff,
            agentMsg.RoomId,
            agentMsg.ThreadId,
            $"msg:{agentMsg.Id:N}",
            DeliveryKind.AgentReply,
            MessageId: agentMsg.Id,
            TurnId: agentMsg.TurnId);

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(duplicate);

        f.WebPush.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task no_push_for_someone_watching_the_chat()
    {
        var fam = await f.FamilyAsync();
        await EnsureLoginAsync(fam.Jeff, "jeff");
        await RegisterDeviceAsync(fam.Jeff, ValidEndpointA, "Desktop");

        await using var client = await HubClient.ConnectAsync(f, fam.Jeff);
        await client.Connection.InvokeAsync("JoinThread", fam.PJThread);
        await client.Connection.InvokeAsync("SetVisibility", true);

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "i am looking right at this");
        f.WebPush.Sent.ShouldBeEmpty();

        // Switching the tab hidden allows pushes to arrive again.
        await client.Connection.InvokeAsync("SetVisibility", false);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "now tab is hidden");
        f.WebPush.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_job_post_and_job_approval_respect_job_notify_and_owner_gate()
    {
        f.ClockAt(JobTestData.MondayAt8NewYork.AddMinutes(-5));
        var setup = await f.SetupOrgAsync("Jeff");
        var jeff = setup.PersonId;
        var amanda = (await f.AddPersonAsync(jeff, "Amanda")).PersonId;
        await EnsureLoginAsync(jeff, "jeff");
        await EnsureLoginAsync(amanda, "amanda");
        await RegisterDeviceAsync(jeff, ValidEndpointA, "Jeff Phone");
        await f.CreateAgentAsync(jeff, provider: "fake", tools: ["danger_tool"]);
        await f.PrivateRoomAsync(jeff, "jules");

        await using var q = f.Query();
        var orgId = (await q.LoadAsync<Meshstead.Orgs.Person>(jeff))!.OrgId;

        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Owner = jeff,
            Agent = "jules",
            Name = "Morning check",
            Schedule = new JobSchedule("0 8 * * 1", null),
            TimeZone = "America/New_York",
            Instruction = "Check status.",
            State = JobState.On,
            NextRunAt = JobTestData.MondayAt8NewYork,
            Notify = true,
        };
        await f.InsertJobsAsync(job);

        // Non-owner gets 404 trying to toggle Notify.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda);
            s.Put.Json(new { notify = false }).ToUrl($"/api/jobs/{job.Id}/notify");
            s.StatusCodeShouldBe(404);
        });

        // Turn Notify off -> scheduled post sends no push.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { notify = false }).ToUrl($"/api/jobs/{job.Id}/notify");
            s.StatusCodeShouldBe(204);
        });

        f.Model.Script(new FakeStep(Text: "Quiet job output."));
        await f.TickJobsAsync(JobTestData.MondayAt8NewYork);
        f.WebPush.Sent.ShouldBeEmpty();

        // Turn Notify back on -> next job run raising an approval card pushes AND Jobs page reports WaitingForApprovalSince.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Put.Json(new { notify = true }).ToUrl($"/api/jobs/{job.Id}/notify");
            s.StatusCodeShouldBe(204);
        });

        f.Model.Script(new FakeStep(Calls: [new FakeCall("c-job-1", "danger_tool", "{}")]));
        await f.TickJobsAsync(JobTestData.NextMondayAt8NewYork);

        f.WebPush.Sent.Count.ShouldBe(1);
        f.WebPush.Sent[0].Payload.Title.ShouldContain("needs your OK");

        var jobsResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(jeff);
            s.Get.Url("/api/jobs");
            s.StatusCodeShouldBe(200);
        });
        var rows = (await jobsResp.ReadAsJsonAsync<JobRows>())!;
        var row = rows.Jobs.Single(j => j.Id == job.Id);
        row.Notify.ShouldBeTrue();
        row.WaitingForApprovalSince.ShouldNotBeNull();
        row.WaitingRoomId.ShouldNotBeNull();
        row.WaitingThreadId.ShouldNotBeNull();
    }

    [Fact]
    public async Task a_gone_device_is_removed()
    {
        var fam = await f.FamilyAsync();
        await EnsureLoginAsync(fam.Jeff, "jeff");
        var device = await RegisterDeviceAsync(fam.Jeff, ValidEndpointA, "Dead Browser");
        f.WebPush.ScriptResult(ValidEndpointA, new WebPushSendResult(WebPushSendOutcome.Gone, 410, "Gone"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "ping dead device");

        await using var q = f.Query();
        (await q.LoadAsync<PushDevice>(device.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task a_failing_device_does_not_block_or_double_ring_a_healthy_device()
    {
        var fam = await f.FamilyAsync();
        await EnsureLoginAsync(fam.Jeff, "jeff");
        await RegisterDeviceAsync(fam.Jeff, ValidEndpointA, "Failing Phone");
        await RegisterDeviceAsync(fam.Jeff, ValidEndpointB, "Healthy Laptop");

        f.WebPush.ScriptSequence(
            ValidEndpointA,
            new WebPushSendResult(WebPushSendOutcome.TransientFailure, 503, "ServiceUnavailable"),
            new WebPushSendResult(WebPushSendOutcome.Sent, 201));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Post.Json(new { text = "ring healthy one" }).ToUrl($"/api/threads/{fam.PJThread}/messages");
                    s.StatusCodeShouldBe(202);
                });
            }));

        // Healthy laptop got 1 push immediately (never retried/double-rung), while phone recovered on retry after 503.
        f.WebPush.Sent.Count(s => s.Endpoint == ValidEndpointB).ShouldBe(1);
        f.WebPush.Sent.Count(s => s.Endpoint == ValidEndpointA).ShouldBe(2);
    }

    [Fact]
    public async Task static_pwa_files_return_no_cache_header_when_present_in_webroot()
    {
        await File.WriteAllTextAsync(Path.Combine(f.WebRoot, "sw.js"), "// worker");
        await File.WriteAllTextAsync(Path.Combine(f.WebRoot, "manifest.webmanifest"), "{\"name\":\"Meshstead\"}");

        var sw = await f.Host.Scenario(s =>
        {
            s.Get.Url("/sw.js");
            s.StatusCodeShouldBe(200);
        });
        sw.Context.Response.Headers.CacheControl.ToString().ShouldBe("no-cache, no-store, must-revalidate");

        var manifest = await f.Host.Scenario(s =>
        {
            s.Get.Url("/manifest.webmanifest");
            s.StatusCodeShouldBe(200);
        });
        manifest.Context.Response.Headers.CacheControl.ToString().ShouldBe("no-cache, no-store, must-revalidate");
        manifest.Context.Response.ContentType.ShouldStartWith("application/manifest+json");
    }

    [Fact]
    public async Task vapid_keys_encrypt_and_sign_a_real_web_push_request()
    {
        await f.SetupOrgAsync("Jeff");

        using var receiver = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var receiverParams = receiver.ExportParameters(false);
        Span<byte> receiverPub = stackalloc byte[65];
        receiverPub[0] = 0x04;
        var qx = receiverParams.Q.X!;
        var qy = receiverParams.Q.Y!;
        qx.CopyTo(receiverPub.Slice(1 + 32 - qx.Length, qx.Length));
        qy.CopyTo(receiverPub.Slice(33 + 32 - qy.Length, qy.Length));
        var authBytes = RandomNumberGenerator.GetBytes(16);

        var device = new PushDevice
        {
            Id = DeliveryIds.DeviceId(ValidEndpointA),
            Endpoint = ValidEndpointA,
            P256dh = DeliveryIds.Base64UrlEncode(receiverPub),
            Auth = DeliveryIds.Base64UrlEncode(authBytes),
        };

        var recorder = new CapturingHttpHandler();
        var transport = new WebPushTransport(
            f.Host.Services.GetRequiredService<IHttpClientFactory>(),
            f.Host.Services.GetRequiredService<VapidKeyStore>(),
            f.Host.Services.GetRequiredService<PublicUrl>());

        var payload = new WebPushPayload("Jules", "Ready for morning review.", "/rooms/1/threads/2", "delivery:1", DeliveryIds.Topic(Guid.NewGuid()));
        var result = await transport.SendWithClientAsync(new HttpClient(recorder), device, payload, CancellationToken.None);

        result.Outcome.ShouldBe(WebPushSendOutcome.Sent);
        recorder.CapturedRequest.ShouldNotBeNull();
        recorder.CapturedRequest.Headers.Authorization.ShouldNotBeNull();
        recorder.CapturedRequest.Headers.Authorization.Scheme.ShouldBe("vapid");
        recorder.CapturedRequest.Headers.GetValues("Topic").Single().ShouldBe(payload.Topic);
        recorder.CapturedRequest.Content!.Headers.ContentEncoding.ShouldContain("aes128gcm");
        Encoding.UTF8.GetString(recorder.CapturedBody!).ShouldNotContain("Ready for morning review.");
    }

    [Fact]
    public async Task deactivated_person_is_skipped_by_request_and_channel_delivery()
    {
        var fam = await f.FamilyAsync();
        await EnsureLoginAsync(fam.Jeff, "jeff");
        await EnsureLoginAsync(fam.Amanda, "amanda");
        await RegisterDeviceAsync(fam.Amanda, ValidEndpointB, "Amanda Phone");

        // Configure Telegram and link Amanda so SendChannelDeliveryHandler has a real channel + account.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { enabled = true, botToken = "123456789:SECRET_TELEGRAM_TOKEN_ABC_0001" })
                .ToUrl("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(204);
        });

        var accountId = ChannelIds.AccountId(TelegramChannel.Id, "amanda-tg-1");
        var deliveryId = Guid.NewGuid();
        Guid orgId;
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            orgId = (await session.LoadAsync<Meshstead.Orgs.Person>(fam.Amanda))!.OrgId;
            session.Store(new ChannelAccount
            {
                Id = accountId,
                OrgId = orgId,
                PersonId = fam.Amanda,
                ChannelId = TelegramChannel.Id,
                ExternalUserId = "amanda-tg-1",
                ExternalSpaceId = "amanda-tg-1",
                DeliveryEnabled = true,
                LinkedAt = f.Clock.GetUtcNow(),
            });
            session.Store(new Meshstead.Delivery.Delivery
            {
                Id = deliveryId,
                OrgId = orgId,
                PersonId = fam.Amanda,
                RoomId = fam.G,
                ThreadId = fam.GThread,
                Kind = DeliveryKind.PersonMessage,
                SourceKey = $"deact-test:{deliveryId:N}",
                CreatedAt = f.Clock.GetUtcNow(),
            });
            await session.SaveChangesAsync();
        }

        // Deactivate Amanda (keep her in a private room or test directly before/after; G is a shared room so DeactivatePerson removes her,
        // and we can also test with DisabledAt set directly so room membership alone would have passed).
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var amanda = await session.LoadAsync<Meshstead.Orgs.Person>(fam.Amanda);
            amanda!.DisabledAt = f.Clock.GetUtcNow();
            session.Store(amanda);
            await session.SaveChangesAsync();
        }

        f.WebPush.Reset();
        f.Telegram.Reset();

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new RequestDelivery(orgId, fam.Amanda, fam.G, fam.GThread, $"deact-req:{Guid.NewGuid():N}",
                DeliveryKind.PersonMessage));

        f.WebPush.Sent.ShouldNotContain(p => p.PersonId == fam.Amanda);
        f.Telegram.Sent.ShouldBeEmpty();

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new SendChannelDelivery(deliveryId, accountId));

        f.Telegram.Sent.ShouldBeEmpty();
    }

    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        public HttpRequestMessage? CapturedRequest { get; private set; }
        public byte[]? CapturedBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedRequest = request;
            CapturedBody = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Created);
        }
    }
}
