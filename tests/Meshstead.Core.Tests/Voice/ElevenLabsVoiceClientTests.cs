using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Voice;

namespace Meshstead.Core.Tests.Voice;

public class ElevenLabsVoiceClientTests
{
    [Fact]
    public async Task SpeakAsync_sends_xi_api_key_and_returns_audio_bytes()
    {
        string? capturedKey = null;
        Uri? capturedUri = null;
        string? capturedJson = null;
        var expectedAudio = new byte[] { 0x49, 0x44, 0x33, 0x04, 0x05 };

        var handler = new StubHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedKey = req.Headers.TryGetValues("xi-api-key", out var vals) ? vals.FirstOrDefault() : null;
            capturedJson = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedAudio),
            };
        });

        using var http = new HttpClient(handler);
        var client = new ElevenLabsVoiceClient(http);

        var result = await client.SpeakAsync(
            new VoiceSpeechRequest(
                new VoiceProviderTarget("https://api.elevenlabs.io/v1/", "el-secret-key-1234", VoiceProviderKinds.ElevenLabs),
                "Hello ElevenLabs",
                "eleven_turbo_v2_5",
                "BVA1oNX6xZt6o7QaUwxr",
                "mp3",
                1.1),
            CancellationToken.None);

        result.Audio.ShouldBe(expectedAudio);
        result.ContentType.ShouldBe("audio/mpeg");
        capturedKey.ShouldBe("el-secret-key-1234");
        capturedUri.ShouldBe(new Uri("https://api.elevenlabs.io/v1/text-to-speech/BVA1oNX6xZt6o7QaUwxr?output_format=mp3_44100_128"));

        using var doc = JsonDocument.Parse(capturedJson!);
        doc.RootElement.GetProperty("text").GetString().ShouldBe("Hello ElevenLabs");
        doc.RootElement.GetProperty("model_id").GetString().ShouldBe("eleven_turbo_v2_5");
        doc.RootElement.GetProperty("voice_settings").GetProperty("speed").GetDouble().ShouldBe(1.1);
    }

    [Fact]
    public async Task TranscribeAsync_posts_scribe_multipart_form_with_xi_api_key()
    {
        string? capturedKey = null;
        Uri? capturedUri = null;
        string? capturedBody = null;

        var handler = new StubHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedKey = req.Headers.TryGetValues("xi-api-key", out var vals) ? vals.FirstOrDefault() : null;
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"text":"hello from scribe"}""", Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var client = new ElevenLabsVoiceClient(http);
        await using var audio = new MemoryStream("wav-bytes"u8.ToArray());

        var result = await client.TranscribeAsync(
            new VoiceTranscriptionRequest(
                new VoiceProviderTarget("", "el-secret-key-1234", VoiceProviderKinds.ElevenLabs),
                audio,
                "clip.wav",
                "audio/wav",
                "scribe_v1",
                Language: "en"),
            CancellationToken.None);

        result.Text.ShouldBe("hello from scribe");
        capturedKey.ShouldBe("el-secret-key-1234");
        capturedUri.ShouldBe(new Uri("https://api.elevenlabs.io/v1/speech-to-text"));
        capturedBody.ShouldNotBeNull();
        capturedBody.ShouldContain("scribe_v1");
        capturedBody.ShouldContain("language_code");
        capturedBody.ShouldContain("clip.wav");
    }

    [Fact]
    public async Task Missing_api_key_throws_VoiceClientException()
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var client = new ElevenLabsVoiceClient(http);

        var ex = await Should.ThrowAsync<VoiceClientException>(() =>
            client.SpeakAsync(
                new VoiceSpeechRequest(new VoiceProviderTarget("", null, VoiceProviderKinds.ElevenLabs), "hi", "eleven_turbo_v2_5", "voice1"),
                CancellationToken.None));

        ex.Message.ShouldContain("API key");
    }

    [Fact]
    public async Task Upstream_error_never_leaks_api_key()
    {
        const string secret = "el-super-secret-key-9999";
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))));
        var client = new ElevenLabsVoiceClient(http);

        var ex = await Should.ThrowAsync<VoiceClientException>(() =>
            client.SpeakAsync(
                new VoiceSpeechRequest(new VoiceProviderTarget("https://api.elevenlabs.io/v1", secret, VoiceProviderKinds.ElevenLabs), "hi", "eleven_turbo_v2_5", "voice1"),
                CancellationToken.None));

        ex.StatusCode.ShouldBe(401);
        ex.Message.ShouldNotContain(secret);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }
}
