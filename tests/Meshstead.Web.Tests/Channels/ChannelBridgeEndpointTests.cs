using System.Text;
using System.Text.Json;
using Meshstead.Channels;
using Meshstead.Secrets;
using Meshstead.Web.Channels;
using Meshstead.Web.Channels.Bridges;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Channels;

[Collection("meshstead")]
public class ChannelBridgeEndpointTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task admin_crud_and_secret_rotation_register_known_secrets_and_never_echo_after_create()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var admin = setup.PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        // Member is refused
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/admin/channels/bridges");
            s.StatusCodeShouldBe(403);
        });

        // Create bridge (auto-generates signing secret)
        var created = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                slug = "matrix",
                displayName = "Matrix Bridge",
                preset = "matrix",
                outboundUrl = "https://bridge.example.com/hook",
                enabled = true,
                allowPrivateNetwork = false,
            }).ToUrl("/api/admin/channels/bridges");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<ChannelBridgeCreatedView>();

        created.ShouldNotBeNull();
        created.Bridge.Slug.ShouldBe("matrix");
        created.Bridge.ChannelId.ShouldBe("bridge:matrix");
        created.Bridge.Preset.ShouldBe("matrix");
        created.Bridge.SupportsButtons.ShouldBeFalse(); // matrix preset default
        created.Bridge.SupportsThreads.ShouldBeTrue();
        created.Bridge.InboundWebhookPath.ShouldBe("/api/channels/bridges/matrix/inbound");
        created.SigningSecret.Length.ShouldBeGreaterThanOrEqualTo(32);

        // Duplicate slug rejected with 409
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                slug = "matrix",
                displayName = "Duplicate",
                preset = "custom",
                outboundUrl = "https://bridge.example.com/hook",
            }).ToUrl("/api/admin/channels/bridges");
            s.StatusCodeShouldBe(409);
        });

        // Signing secret is registered in IKnownSecrets
        var known = await f.Host.Services.GetRequiredService<ChannelSecretStore>().ListAsync(CancellationToken.None);
        known.ShouldContain(created.SigningSecret);

        // List does not echo plaintext secret
        var listResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/channels/bridges");
            s.StatusCodeShouldBe(200);
        });
        listResp.ReadAsText().ShouldNotContain(created.SigningSecret);

        // Rotate secret
        var rotated = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url("/api/admin/channels/bridges/matrix/rotate-secret");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<ChannelBridgeCreatedView>();

        rotated.ShouldNotBeNull();
        rotated.Bridge.Slug.ShouldBe("matrix");
        rotated.SigningSecret.ShouldNotBe(created.SigningSecret);
        var rotatedKnown = await f.Host.Services.GetRequiredService<ChannelSecretStore>().ListAsync(CancellationToken.None);
        rotatedKnown.ShouldContain(rotated.SigningSecret);
        rotatedKnown.ShouldNotContain(created.SigningSecret);

        await using var q = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var adminOrgId = (await q.LoadAsync<Meshstead.Orgs.Person>(admin))!.OrgId;

        var resolvedBot = await f.Host.Services.GetRequiredService<ChannelSecretStore>().TryResolveBotForDeliveryAsync(
            adminOrgId,
            "bridge:matrix",
            new ChannelAccount { OrgId = adminOrgId, PersonId = admin, ChannelId = "bridge:matrix" },
            agentId: null,
            isPrivateRoom: true,
            CancellationToken.None);
        resolvedBot.ShouldNotBeNull();
        ChannelBridgeSecretEnvelope.TryUnpack(resolvedBot.Value.Secret, out var resolvedOrgId, out var rawResolvedSecret).ShouldBeTrue();
        resolvedOrgId.ShouldBe(adminOrgId);
        rawResolvedSecret.ShouldBe(rotated.SigningSecret);

        // Delete removes bridge from directory and list
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/admin/channels/bridges/matrix");
            s.StatusCodeShouldBe(204);
        });
        f.Host.Services.GetRequiredService<ChannelDirectory>().Has("bridge:matrix").ShouldBeFalse();
    }

    [Fact]
    public async Task inbound_endpoint_enforces_hmac_replay_size_cap_and_links_user()
    {
        var setup = await f.SetupOrgAsync("Admin");
        var admin = setup.PersonId;

        var created = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                slug = "signal-home",
                displayName = "Signal Home",
                preset = "signal",
                outboundUrl = "https://bridge.example.com/signal",
                enabled = true,
            }).ToUrl("/api/admin/channels/bridges");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<ChannelBridgeCreatedView>();

        var secret = created!.SigningSecret;
        var path = created.Bridge.InboundWebhookPath;
        var now = f.Clock.GetUtcNow();

        // Unknown slug -> 401
        await f.Host.Scenario(s =>
        {
            s.Post.Text("""{"event":"ping"}""").ToUrl("/api/channels/bridges/no-such-bridge/inbound");
            s.WithRequestHeader("Content-Type", "application/json");
            s.StatusCodeShouldBe(401);
        });

        // Missing signature -> 401
        await f.Host.Scenario(s =>
        {
            s.Post.Text("""{"event":"ping"}""").ToUrl(path);
            s.WithRequestHeader("Content-Type", "application/json");
            s.StatusCodeShouldBe(401);
        });

        // Expired replay timestamp -> 401
        var pingBody = Encoding.UTF8.GetBytes("""{"event":"ping"}""");
        var staleSig = ChannelBridgeSignature.Sign(secret, pingBody, now.AddSeconds(-301));
        await f.Host.Scenario(s =>
        {
            s.Post.Text("""{"event":"ping"}""").ToUrl(path);
            s.WithRequestHeader("Content-Type", "application/json");
            s.WithRequestHeader(ChannelBridgeRules.SignatureHeader, staleSig);
            s.StatusCodeShouldBe(401);
        });

        // Oversized body (> 256 KiB) -> 413
        var huge = new string('x', ChannelBridgeRules.MaxBodyBytes + 64);
        await f.Host.Scenario(s =>
        {
            s.Post.Text(huge).ToUrl(path);
            s.WithRequestHeader("Content-Type", "application/json");
            s.StatusCodeShouldBe(413);
        });

        // Valid signed ping -> 200
        var validPingSig = ChannelBridgeSignature.Sign(secret, pingBody, now);
        await f.Host.Scenario(s =>
        {
            s.Post.Text("""{"event":"ping"}""").ToUrl(path);
            s.WithRequestHeader("Content-Type", "application/json");
            s.WithRequestHeader(ChannelBridgeRules.SignatureHeader, validPingSig);
            s.StatusCodeShouldBe(200);
        });

        // Bridge appears in /api/me/channels and supports /link-code + signed inbound /link + unlink
        var myChannels = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/me/channels");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<IReadOnlyList<MyChannelView>>();
        myChannels!.ShouldContain(c => c.ChannelId == "bridge:signal-home" && c.Configured && !c.Linked);

        var linkCode = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url("/api/me/channels/bridge:signal-home/link-code");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<LinkCodeView>();

        var linkMsgJson = JsonSerializer.Serialize(new
        {
            @event = "message",
            externalUserId = "+15551234567",
            externalUserDisplay = "Admin Signal",
            externalSpaceId = "+15551234567",
            externalMessageId = "sig-msg-1",
            isDirectMessage = true,
            text = $"/link {linkCode!.Code}",
        });
        var linkMsgBytes = Encoding.UTF8.GetBytes(linkMsgJson);
        var linkSig = ChannelBridgeSignature.Sign(secret, linkMsgBytes, now);

        await f.Host.Scenario(s =>
        {
            s.Post.Text(linkMsgJson).ToUrl(path);
            s.WithRequestHeader("Content-Type", "application/json");
            s.WithRequestHeader(ChannelBridgeRules.SignatureHeader, linkSig);
            s.StatusCodeShouldBe(200);
        });

        var afterLink = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/me/channels");
            s.StatusCodeShouldBe(200);
        })).ReadAsJsonAsync<IReadOnlyList<MyChannelView>>();
        afterLink!.ShouldContain(c => c.ChannelId == "bridge:signal-home" && c.Linked && c.ExternalDisplay == "Admin Signal");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Delete.Url("/api/me/channels/bridge:signal-home");
            s.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public void replay_guard_keys_on_verified_timestamp_and_body_not_raw_header()
    {
        var bridgeId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var secret = ChannelBridgeSignature.GenerateSecret();
        var body = Encoding.UTF8.GetBytes("{\"event\":\"message\",\"text\":\"hello\"}");

        var originalSig = ChannelBridgeSignature.Sign(secret, body, now);
        var mutatedSig = originalSig + ",x=1";

        ChannelBridgeSignature.TryVerify(originalSig, body, secret, now, out var ts1, out _).ShouldBeTrue();
        ChannelBridgeSignature.TryVerify(mutatedSig, body, secret, now, out var ts2, out _).ShouldBeTrue();
        ts2.ShouldBe(ts1);

        BridgeInboundGuard.TryRecordReplay(bridgeId, ts1, body, now).ShouldBeTrue();
        BridgeInboundGuard.TryRecordReplay(bridgeId, ts2, body, now).ShouldBeFalse();
    }
}
