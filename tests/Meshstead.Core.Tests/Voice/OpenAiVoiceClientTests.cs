using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Voice;

namespace Meshstead.Core.Tests.Voice;

public class OpenAiVoiceClientTests
{
    [Fact]
    public async Task TranscribeAsync_sends_multipart_form_and_parses_json_text()
    {
        string? capturedAuth = null;
        Uri? capturedUri = null;
        string? capturedBody = null;
        string? capturedContentType = null;

        var handler = new StubHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedContentType = req.Content?.Headers.ContentType?.ToString();
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"text":"hello voice world"}""", Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var client = new OpenAiVoiceClient(http);
        await using var audio = new MemoryStream("fake-ogg-bytes"u8.ToArray());

        var result = await client.TranscribeAsync(
            new VoiceTranscriptionRequest(
                new VoiceProviderTarget("https://api.example.test/v1/", "sk-test-secret-1234"),
                audio,
                "note.ogg",
                "audio/ogg",
                "whisper-1",
                Language: "en"),
            CancellationToken.None);

        result.Text.ShouldBe("hello voice world");
        capturedUri.ShouldBe(new Uri("https://api.example.test/v1/audio/transcriptions"));
        capturedAuth.ShouldBe("Bearer sk-test-secret-1234");
        capturedContentType.ShouldNotBeNull();
        capturedContentType.ShouldContain("multipart/form-data");
        capturedBody.ShouldNotBeNull();
        capturedBody.ShouldContain("whisper-1");
        capturedBody.ShouldContain("note.ogg");
        capturedBody.ShouldContain("fake-ogg-bytes");
    }

    [Fact]
    public async Task SpeakAsync_sends_json_payload_and_returns_audio_bytes()
    {
        string? capturedJson = null;
        Uri? capturedUri = null;
        var expectedAudio = new byte[] { 0x49, 0x44, 0x33, 0x01, 0x02 };

        var handler = new StubHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedJson = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedAudio),
            };
        });

        using var http = new HttpClient(handler);
        var client = new OpenAiVoiceClient(http);

        var result = await client.SpeakAsync(
            new VoiceSpeechRequest(
                new VoiceProviderTarget("https://api.example.test/v1", "sk-test-secret-1234"),
                "Hello there",
                "tts-1",
                "nova",
                "mp3",
                1.25),
            CancellationToken.None);

        result.Audio.ShouldBe(expectedAudio);
        result.ContentType.ShouldBe("audio/mpeg");
        capturedUri.ShouldBe(new Uri("https://api.example.test/v1/audio/speech"));

        using var doc = JsonDocument.Parse(capturedJson!);
        doc.RootElement.GetProperty("model").GetString().ShouldBe("tts-1");
        doc.RootElement.GetProperty("input").GetString().ShouldBe("Hello there");
        doc.RootElement.GetProperty("voice").GetString().ShouldBe("nova");
        doc.RootElement.GetProperty("response_format").GetString().ShouldBe("mp3");
        doc.RootElement.GetProperty("speed").GetDouble().ShouldBe(1.25);
    }

    [Fact]
    public async Task Upstream_error_throws_VoiceClientException_without_leaking_api_key()
    {
        const string secretKey = "sk-super-secret-voice-key-9999";
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));

        using var http = new HttpClient(handler);
        var client = new OpenAiVoiceClient(http);

        var ex = await Should.ThrowAsync<VoiceClientException>(() =>
            client.SpeakAsync(
                new VoiceSpeechRequest(
                    new VoiceProviderTarget("https://api.example.test/v1", secretKey),
                    "hi",
                    "tts-1",
                    "alloy"),
                CancellationToken.None));

        ex.StatusCode.ShouldBe(401);
        ex.Message.ShouldNotContain(secretKey);
    }

    [Fact]
    public async Task SpeakAsync_rejects_oversized_response_exceeding_MaxAudioBytes()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[2048]),
        }));

        using var http = new HttpClient(handler);
        var client = new OpenAiVoiceClient(http);

        var ex = await Should.ThrowAsync<VoiceClientException>(() =>
            client.SpeakAsync(
                new VoiceSpeechRequest(
                    new VoiceProviderTarget("https://api.example.test/v1", "sk-test"),
                    "hi",
                    "tts-1",
                    "alloy",
                    MaxAudioBytes: 1024),
                CancellationToken.None));

        ex.Message.ShouldContain("exceeded maximum allowed size");
    }

    [Theory]
    [InlineData("ftp://api.example.test/v1")]
    [InlineData("https://user:pass@api.example.test/v1")]
    [InlineData("https://api.example.test/v1?foo=bar")]
    public async Task Invalid_BaseUrl_is_rejected_with_VoiceClientException(string badUrl)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var http = new HttpClient(handler);
        var client = new OpenAiVoiceClient(http);

        await Should.ThrowAsync<VoiceClientException>(() =>
            client.SpeakAsync(
                new VoiceSpeechRequest(new VoiceProviderTarget(badUrl, "sk-test"), "hi", "tts-1", "alloy"),
                CancellationToken.None));
    }

    [Fact]
    public async Task Network_exception_does_not_leak_raw_exception_details_or_api_key()
    {
        const string secretKey = "sk-network-secret-key-9999";
        var handler = new StubHandler((_, _) => throw new HttpRequestException($"Internal host 10.99.88.77 failed with {secretKey}"));

        using var http = new HttpClient(handler);
        var client = new OpenAiVoiceClient(http);

        var ex = await Should.ThrowAsync<VoiceClientException>(() =>
            client.SpeakAsync(
                new VoiceSpeechRequest(new VoiceProviderTarget("https://api.example.test/v1", secretKey), "hi", "tts-1", "alloy"),
                CancellationToken.None));

        ex.Message.ShouldNotContain("10.99.88.77");
        ex.Message.ShouldNotContain(secretKey);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }
}
