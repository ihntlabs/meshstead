using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Meshstead.Voice;

namespace Meshstead.Core.Tests.Voice;

public class EdgeTtsClientTests
{
    [Fact]
    public void GenerateSecMsGec_is_deterministic_within_5_minute_bucket()
    {
        var t1 = new DateTimeOffset(2026, 12, 5, 12, 1, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 5, 12, 4, 59, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 12, 5, 12, 5, 0, TimeSpan.Zero);

        var g1 = EdgeTtsClient.GenerateSecMsGec(t1);
        var g2 = EdgeTtsClient.GenerateSecMsGec(t2);
        var g3 = EdgeTtsClient.GenerateSecMsGec(t3);

        g1.Length.ShouldBe(64);
        g1.ShouldBe(g2);
        g3.ShouldNotBe(g1);
    }

    [Fact]
    public void BuildSsml_escapes_xml_strips_control_chars_and_formats_rate()
    {
        var ssml = EdgeTtsClient.BuildSsml("en-US-AriaNeural", "Hi <Jeff> & \"friends\"\x01!", 1.25);

        ssml.ShouldContain("name='en-US-AriaNeural'");
        ssml.ShouldContain("rate='+25%'");
        ssml.ShouldContain("Hi &lt;Jeff&gt; &amp; &quot;friends&quot;!");
        ssml.ShouldNotContain("\x01");
    }

    [Fact]
    public async Task TranscribeAsync_throws_VoiceClientException()
    {
        var client = new EdgeTtsClient();
        await using var audio = new MemoryStream([1, 2, 3]);
        await Should.ThrowAsync<VoiceClientException>(() =>
            client.TranscribeAsync(
                new VoiceTranscriptionRequest(new VoiceProviderTarget("", null, VoiceProviderKinds.Edge), audio, "a.wav", "audio/wav", ""),
                CancellationToken.None));
    }

    [Fact]
    public async Task SpeakAsync_streams_binary_audio_frames_over_websocket()
    {
        var expectedAudio = new byte[] { 0x49, 0x44, 0x33, 0x10, 0x20, 0x30 };
        var port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var receivedFrames = new List<string>();
        string? capturedQuery = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            capturedQuery = ctx.Request.Url?.Query;
            var wsContext = await ctx.AcceptWebSocketAsync(null);
            using var ws = wsContext.WebSocket;
            var buf = new byte[8192];
            for (var i = 0; i < 2; i++)
            {
                var res = await ws.ReceiveAsync(buf, cts.Token);
                receivedFrames.Add(Encoding.UTF8.GetString(buf, 0, res.Count));
            }

            var header = Encoding.UTF8.GetBytes("Path:audio\r\nContent-Type:audio/mpeg\r\n");
            var frame = new byte[2 + header.Length + expectedAudio.Length];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), (ushort)header.Length);
            header.CopyTo(frame, 2);
            expectedAudio.CopyTo(frame, 2 + header.Length);

            await ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, cts.Token);
            await ws.SendAsync(Encoding.UTF8.GetBytes("Path:turn.end\r\n\r\n{}"), WebSocketMessageType.Text, endOfMessage: true, cts.Token);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
        }, cts.Token);

        var client = new EdgeTtsClient();
        var result = await client.SpeakAsync(
            new VoiceSpeechRequest(
                new VoiceProviderTarget($"ws://127.0.0.1:{port}/ws", null, VoiceProviderKinds.Edge),
                "Hello Edge",
                "",
                "en-US-AriaNeural"),
            cts.Token);

        await serverTask;

        result.Audio.ShouldBe(expectedAudio);
        result.ContentType.ShouldBe("audio/mpeg");
        capturedQuery.ShouldNotBeNull();
        capturedQuery.ShouldContain("Ocp-Apim-Subscription-Key=");
        capturedQuery.ShouldContain("Sec-MS-GEC=");
        receivedFrames.Count.ShouldBe(2);
        receivedFrames[0].ShouldContain("Path:speech.config");
        receivedFrames[1].ShouldContain("Path:ssml");
        receivedFrames[1].ShouldContain("Hello Edge");
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
