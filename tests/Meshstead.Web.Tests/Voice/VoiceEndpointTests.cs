using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Channels;
using Meshstead.Channels.Telegram;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.ApiKeys;
using Meshstead.Web.Channels;
using Meshstead.Web.Voice;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Voice;

[Collection("meshstead")]
public class VoiceEndpointTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task admin_voice_config_and_member_status_round_trip()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;

        // Default status is disabled
        var memberInitial = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/voice/status");
            s.StatusCodeShouldBeOk();
        })).ReadAsJsonAsync<VoiceStatusView>();
        memberInitial!.SttEnabled.ShouldBeFalse();
        memberInitial.TtsEnabled.ShouldBeFalse();

        // Add an OpenAI-compatible provider
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutProvider("openai-compatible", "http://127.0.0.1:9999/v1", "sk-voice-test-1234567890"))
                .ToUrl("/api/admin/providers/voice-prov");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        // Member cannot PUT /api/admin/voice (403)
        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Put.Json(new PutVoice(true, "voice-prov", "whisper-1", true, "voice-prov", "tts-1", "alloy", null))
                .ToUrl("/api/admin/voice");
            s.StatusCodeShouldBe(HttpStatusCode.Forbidden);
        });

        // Admin saves voice config
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutVoice(true, "voice-prov", "whisper-1", true, "voice-prov", "tts-1", "nova", 10 * 1024 * 1024))
                .ToUrl("/api/admin/voice");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        var adminView = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url("/api/admin/voice");
            s.StatusCodeShouldBeOk();
        })).ReadAsJsonAsync<VoiceAdminView>();
        adminView!.SttEnabled.ShouldBeTrue();
        adminView.SttProvider.ShouldBe("voice-prov");
        adminView.TtsEnabled.ShouldBeTrue();
        adminView.TtsVoice.ShouldBe("nova");
        adminView.MaxAudioBytes.ShouldBe(10 * 1024 * 1024);

        var memberStatus = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Get.Url("/api/voice/status");
            s.StatusCodeShouldBeOk();
        })).ReadAsJsonAsync<VoiceStatusView>();
        memberStatus!.SttEnabled.ShouldBeTrue();
        memberStatus.TtsEnabled.ShouldBeTrue();
        memberStatus.MaxAudioBytes.ShouldBe(10 * 1024 * 1024);
    }

    [Fact]
    public async Task transcribe_speak_and_v1_audio_endpoints_work_with_api_key_and_session()
    {
        await using var upstream = await LoopbackVoiceServer.StartAsync();

        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, id: "jules", displayName: "Jules", provider: "fake");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutProvider("openai-compatible", upstream.BaseUrl, "sk-voice-test-1234567890"))
                .ToUrl("/api/admin/providers/voice-loopback");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutVoice(true, "voice-loopback", "whisper-1", true, "voice-loopback", "tts-1", "alloy", null))
                .ToUrl("/api/admin/voice");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        // 1. /api/voice/transcribe (Member session)
        using var form1 = new MultipartFormDataContent();
        var file1 = new ByteArrayContent("audio-data"u8.ToArray());
        file1.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/webm");
        form1.Add(file1, "file", "clip.webm");

        var transcribeRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.MultipartFormData(form1).ToUrl("/api/voice/transcribe");
            s.StatusCodeShouldBeOk();
        });
        var transcribed = await transcribeRes.ReadAsJsonAsync<TranscribeVoiceResponse>();
        transcribed!.Text.ShouldBe("transcribed hello");

        // 2. /api/voice/speak (Member session)
        var speakRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new { text = "say hi" }).ToUrl("/api/voice/speak");
            s.StatusCodeShouldBeOk();
            s.ContentTypeShouldBe("audio/mpeg");
        });
        (await ReadBytesAsync(speakRes)).ShouldBe(LoopbackVoiceServer.SampleAudio);

        // 3. Create Personal API key for /v1/audio/*
        var keyRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new CreateApiKey("Voice Key", "jules")).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(HttpStatusCode.Created);
        });
        var apiKey = (await keyRes.ReadAsJsonAsync<ApiKeyCreated>())!.Key;

        // 4. POST /v1/audio/transcriptions with Bearer key
        using var form2 = new MultipartFormDataContent();
        var file2 = new ByteArrayContent("audio-data-v1"u8.ToArray());
        file2.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/ogg");
        form2.Add(file2, "file", "v1.ogg");

        var v1Transcribe = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {apiKey}");
            s.Post.MultipartFormData(form2).ToUrl("/v1/audio/transcriptions");
            s.StatusCodeShouldBeOk();
        });
        using (var doc = JsonDocument.Parse(await v1Transcribe.ReadAsTextAsync()))
        {
            doc.RootElement.GetProperty("text").GetString().ShouldBe("transcribed hello");
        }

        // 5. POST /v1/audio/speech with Bearer key
        var v1Speak = await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {apiKey}");
            s.Post.Json(new { model = "tts-1", input = "hello v1", voice = "nova" }).ToUrl("/v1/audio/speech");
            s.StatusCodeShouldBeOk();
            s.ContentTypeShouldBe("audio/mpeg");
        });
        (await ReadBytesAsync(v1Speak)).ShouldBe(LoopbackVoiceServer.SampleAudio);
    }

    [Fact]
    public async Task telegram_inbound_voice_note_is_transcribed_when_stt_enabled()
    {
        await using var upstream = await LoopbackVoiceServer.StartAsync();

        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, id: "jules", displayName: "Jules", provider: "fake");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutProvider("openai-compatible", upstream.BaseUrl, "sk-voice-test-1234567890"))
                .ToUrl("/api/admin/providers/voice-tg");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutVoice(true, "voice-tg", "whisper-1", false, null, null, null, null))
                .ToUrl("/api/admin/voice");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        // Enable Telegram channel & link member
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { enabled = true, botToken = "123456789:SECRET_TELEGRAM_TOKEN_VOICE_0001" })
                .ToUrl("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        var codeResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Url("/api/me/channels/telegram/link-code");
            s.StatusCodeShouldBeOk();
        });
        var linkCode = (await codeResp.ReadAsJsonAsync<LinkCodeView>())!.Code;

        var sink = f.Host.Services.GetRequiredService<IChannelInboundSink>();
        await sink.HandleMessageAsync(new ChannelInboundMessage(
            TelegramChannel.Id,
            "tg-user-voice-1",
            "@voiceuser",
            "tg-chat-voice-1",
            true,
            "100",
            null,
            $"/link {linkCode}",
            DateTimeOffset.UtcNow), CancellationToken.None);

        // Stage voice file in TestTelegramBotApi and send inbound voice message
        f.Telegram.Files["voice-file-1"] = "ogg-bytes"u8.ToArray();
        await sink.HandleMessageAsync(new ChannelInboundMessage(
            TelegramChannel.Id,
            "tg-user-voice-1",
            "@voiceuser",
            "tg-chat-voice-1",
            true,
            "101",
            null,
            "",
            DateTimeOffset.UtcNow,
            Attachments: [new ChannelInboundAttachment("audio", "voice-file-1", "voice.ogg", "audio/ogg", 9)]),
            CancellationToken.None);

        await using var q = f.Query();
        var memberId = member.ToString();
        var messages = await q.Query<MessageRecord>().Where(m => m.AuthorId == memberId).ToListAsync();
        messages.ShouldContain(m => m.Text.Contains("[Voice note]: transcribed hello", StringComparison.Ordinal));
    }

    [Fact]
    public async Task oversized_upload_returns_413_and_invalid_api_key_returns_401()
    {
        await using var upstream = await LoopbackVoiceServer.StartAsync();

        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        await f.CreateAgentAsync(admin, id: "jules", displayName: "Jules", provider: "fake");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutProvider("openai-compatible", upstream.BaseUrl, "sk-voice-test-1234567890"))
                .ToUrl("/api/admin/providers/voice-size");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new PutVoice(true, "voice-size", "whisper-1", true, "voice-size", "tts-1", "alloy", 1024))
                .ToUrl("/api/admin/voice");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        var bigBytes = new byte[2048];
        using var form1 = new MultipartFormDataContent();
        var file1 = new ByteArrayContent(bigBytes);
        file1.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/webm");
        form1.Add(file1, "file", "big.webm");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.MultipartFormData(form1).ToUrl("/api/voice/transcribe");
            s.StatusCodeShouldBe(HttpStatusCode.RequestEntityTooLarge);
        });

        var keyRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(member);
            s.Post.Json(new CreateApiKey("Voice Key", "jules")).ToUrl("/api/me/api-keys");
            s.StatusCodeShouldBe(HttpStatusCode.Created);
        });
        var apiKey = (await keyRes.ReadAsJsonAsync<ApiKeyCreated>())!.Key;

        using var form2 = new MultipartFormDataContent();
        var file2 = new ByteArrayContent(bigBytes);
        file2.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/ogg");
        form2.Add(file2, "file", "big.ogg");

        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", $"Bearer {apiKey}");
            s.Post.MultipartFormData(form2).ToUrl("/v1/audio/transcriptions");
            s.StatusCodeShouldBe(HttpStatusCode.RequestEntityTooLarge);
        });

        // Invalid API key returns 401 on /v1/audio/*
        await f.Host.Scenario(s =>
        {
            s.WithRequestHeader("Authorization", "Bearer msk_invalid_key_0000");
            s.Post.Json(new { model = "tts-1", input = "hello" }).ToUrl("/v1/audio/speech");
            s.StatusCodeShouldBe(HttpStatusCode.Unauthorized);
        });
    }

    [Fact]
    public async Task voice_settings_are_isolated_per_org_and_channel_falls_back_gracefully()
    {
        var admin1 = (await f.SetupOrgAsync("Admin1")).PersonId;

        var org2Id = Guid.NewGuid();
        var admin2 = Guid.NewGuid();
        await using (var storeSession = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            storeSession.Store(new Organization { Id = org2Id, Name = "Org2" });
            storeSession.Store(new Person { Id = admin2, OrgId = org2Id, DisplayName = "Admin2", Role = OrgRole.Admin, CreatedAt = DateTimeOffset.UtcNow });
            await storeSession.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin1);
            s.Put.Json(new PutProvider("openai-compatible", "http://127.0.0.1:9999/v1", "sk-voice-test-1234567890"))
                .ToUrl("/api/admin/providers/voice-org1");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin1);
            s.Put.Json(new PutVoice(true, "voice-org1", "whisper-1", true, "voice-org1", "tts-1", "alloy", null))
                .ToUrl("/api/admin/voice");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        // Org2 remains disabled
        var org2Status = await (await f.Host.Scenario(s =>
        {
            s.AsPerson(admin2);
            s.Get.Url("/api/voice/status");
            s.StatusCodeShouldBeOk();
        })).ReadAsJsonAsync<VoiceStatusView>();
        org2Status!.SttEnabled.ShouldBeFalse();
        org2Status.TtsEnabled.ShouldBeFalse();

        // Channel inbound voice note when STT is disabled on Org1: voice+caption posts caption; voice-only replies gracefully
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin1);
            s.Put.Json(new PutVoice(false, null, null, false, null, null, null, null))
                .ToUrl("/api/admin/voice");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        var member1 = (await f.AddPersonAsync(admin1, "Member1")).PersonId;
        await f.CreateAgentAsync(admin1, id: "jules1", displayName: "Jules1", provider: "fake");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin1);
            s.Put.Json(new { enabled = true, botToken = "123456789:SECRET_TELEGRAM_TOKEN_ORG2_0001" })
                .ToUrl("/api/admin/channels/telegram");
            s.StatusCodeShouldBe(HttpStatusCode.NoContent);
        });

        var codeResp = await f.Host.Scenario(s =>
        {
            s.AsPerson(member1);
            s.Post.Url("/api/me/channels/telegram/link-code");
            s.StatusCodeShouldBeOk();
        });
        var linkCode = (await codeResp.ReadAsJsonAsync<LinkCodeView>())!.Code;

        var sink = f.Host.Services.GetRequiredService<IChannelInboundSink>();
        await sink.HandleMessageAsync(new ChannelInboundMessage(
            TelegramChannel.Id,
            "tg-user-org2",
            "@org2user",
            "tg-chat-org2",
            true,
            "200",
            null,
            $"/link {linkCode}",
            DateTimeOffset.UtcNow), CancellationToken.None);

        // Voice-only message with STT disabled: does not crash, sends polite fallback reply
        await sink.HandleMessageAsync(new ChannelInboundMessage(
            TelegramChannel.Id,
            "tg-user-org2",
            "@org2user",
            "tg-chat-org2",
            true,
            "201",
            null,
            "",
            DateTimeOffset.UtcNow,
            Attachments: [new ChannelInboundAttachment("audio", "missing-file", "voice.ogg", "audio/ogg", 10)]),
            CancellationToken.None);

        // Voice + caption with STT disabled: still posts the caption
        await sink.HandleMessageAsync(new ChannelInboundMessage(
            TelegramChannel.Id,
            "tg-user-org2",
            "@org2user",
            "tg-chat-org2",
            true,
            "202",
            null,
            "caption fallback text",
            DateTimeOffset.UtcNow,
            Attachments: [new ChannelInboundAttachment("audio", "missing-file", "voice.ogg", "audio/ogg", 10)]),
            CancellationToken.None);

        await using var q = f.Query();
        var member1Id = member1.ToString();
        var messages = await q.Query<MessageRecord>().Where(m => m.AuthorId == member1Id).ToListAsync();
        messages.ShouldContain(m => m.Text == "caption fallback text");
    }

    private static async Task<byte[]> ReadBytesAsync(IScenarioResult result)
    {
        await using var ms = new MemoryStream();
        await result.Context.Response.Body.CopyToAsync(ms);
        return ms.ToArray();
    }

    private sealed class LoopbackVoiceServer : IAsyncDisposable
    {
        public static readonly byte[] SampleAudio = [0x49, 0x44, 0x33, 0x03, 0x00];
        private readonly WebApplication _app;
        public string BaseUrl { get; }

        private LoopbackVoiceServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<LoopbackVoiceServer> StartAsync()
        {
            var port = GetFreePort();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            var app = builder.Build();

            app.MapPost("/v1/audio/transcriptions", () => Results.Json(new { text = "transcribed hello" }));
            app.MapPost("/v1/audio/speech", () => Results.File(SampleAudio, "audio/mpeg"));

            await app.StartAsync();
            return new LoopbackVoiceServer(app, $"http://127.0.0.1:{port}/v1");
        }

        private static int GetFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }
}
