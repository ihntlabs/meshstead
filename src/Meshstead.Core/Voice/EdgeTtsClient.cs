using System.Buffers.Binary;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Voice;

/// <summary>
/// Free, zero-API-key Microsoft Edge neural TTS over WebSocket (<c>ClientWebSocket</c>).
/// Does not support speech-to-text.
/// </summary>
public sealed class EdgeTtsClient(TimeProvider? clock = null, Func<ClientWebSocket>? socketFactory = null) : IVoiceClient
{
    public const string DefaultEndpoint = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";
    public const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    public const string ChromiumFullVersion = "143.0.3650.75";
    private const long WinEpochSeconds = 11_644_473_600L;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<ClientWebSocket> _socketFactory = socketFactory ?? (() => new ClientWebSocket());

    public Task<VoiceTranscriptionResult> TranscribeAsync(VoiceTranscriptionRequest request, CancellationToken ct) =>
        throw new VoiceClientException("Edge TTS does not support speech-to-text.");

    public async Task<VoiceSpeechResult> SpeakAsync(VoiceSpeechRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var voice = string.IsNullOrWhiteSpace(request.Voice) ? VoiceSettings.DefaultEdgeTtsVoice : request.Voice.Trim();
        var maxBytes = request.MaxAudioBytes > 0 ? request.MaxAudioBytes : VoiceSettings.DefaultMaxAudioBytes;
        var baseUrl = ValidateWsEndpoint(request.Target.BaseUrl);

        var connectionId = Guid.NewGuid().ToString("N");
        var secMsGec = GenerateSecMsGec(_clock.GetUtcNow());
        var wsUri = new Uri(
            $"{baseUrl}?TrustedClientToken={TrustedClientToken}&ConnectionId={connectionId}&Sec-MS-GEC={secMsGec}&Sec-MS-GEC-Version=1-{ChromiumFullVersion}");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);
        var linkedCt = timeoutCts.Token;

        using var ws = _socketFactory();
        ConfigureHeaders(ws);

        try
        {
            await ws.ConnectAsync(wsUri, linkedCt);

            var timestamp = FormatEdgeTimestamp(_clock.GetUtcNow());
            var configFrame =
                $"X-Timestamp:{timestamp}\r\nContent-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n" +
                """{"context":{"synthesis":{"audio":{"metadataoptions":{"sentenceBoundaryEnabled":"false","wordBoundaryEnabled":"false"},"outputFormat":"audio-24khz-48kbitrate-mono-mp3"}}}}""";
            await SendTextAsync(ws, configFrame, linkedCt);

            var requestId = Guid.NewGuid().ToString("N");
            var ssml = BuildSsml(voice, request.Input, request.Speed);
            var ssmlFrame =
                $"X-RequestId:{requestId}\r\nContent-Type:application/ssml+xml\r\nX-Timestamp:{timestamp}Z\r\nPath:ssml\r\n\r\n{ssml}";
            await SendTextAsync(ws, ssmlFrame, linkedCt);

            using var audioStream = new MemoryStream();
            var receiveBuffer = new byte[16 * 1024];
            using var frameBuffer = new MemoryStream();

            while (ws.State == WebSocketState.Open)
            {
                frameBuffer.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(receiveBuffer, linkedCt);
                    if (result.MessageType == WebSocketMessageType.Close)
                        break;

                    if (frameBuffer.Length + result.Count > maxBytes + 65_536)
                        throw new VoiceClientException($"Speech synthesis response exceeded maximum allowed size of {maxBytes} bytes.");

                    frameBuffer.Write(receiveBuffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                    break;

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(frameBuffer.GetBuffer(), 0, (int)frameBuffer.Length);
                    if (text.Contains("Path:turn.end", StringComparison.Ordinal))
                        break;
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Binary && frameBuffer.Length >= 2)
                {
                    var buf = frameBuffer.GetBuffer();
                    var totalLen = (int)frameBuffer.Length;
                    var headerLen = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(0, 2));
                    if (2 + headerLen <= totalLen)
                    {
                        var header = Encoding.UTF8.GetString(buf, 2, headerLen);
                        if (header.Contains("Path:audio", StringComparison.Ordinal))
                        {
                            var payloadLen = totalLen - (2 + headerLen);
                            if (audioStream.Length + payloadLen > maxBytes)
                                throw new VoiceClientException($"Speech synthesis response exceeded maximum allowed size of {maxBytes} bytes.");
                            if (payloadLen > 0)
                                audioStream.Write(buf, 2 + headerLen, payloadLen);
                        }
                    }
                }
            }

            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
                }
                catch
                {
                    // Ignore close handshake errors once audio has been received.
                }
            }

            var bytes = audioStream.ToArray();
            if (bytes.Length == 0)
                throw new VoiceClientException("Edge TTS returned no audio data.");

            return new VoiceSpeechResult(bytes, "audio/mpeg");
        }
        catch (VoiceClientException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new VoiceClientException("Speech synthesis request timed out.");
        }
        catch (Exception)
        {
            throw new VoiceClientException("Speech synthesis request could not reach Edge TTS.");
        }
    }

    internal static string GenerateSecMsGec(DateTimeOffset utcNow)
    {
        var seconds = utcNow.ToUnixTimeSeconds() + WinEpochSeconds;
        seconds -= seconds % 300;
        var ticks = seconds * 10_000_000L;
        var input = Encoding.ASCII.GetBytes($"{ticks}{TrustedClientToken}");
        return Convert.ToHexString(SHA256.HashData(input));
    }

    internal static string BuildSsml(string voice, string text, double? speed)
    {
        var cleanVoice = EscapeXml(StripControlChars(voice));
        var cleanText = EscapeXml(StripControlChars(text));

        var rate = "+0%";
        if (speed is { } s)
        {
            var clamped = Math.Clamp(s, 0.5, 2.0);
            var pct = (int)Math.Round((clamped - 1.0) * 100);
            rate = pct >= 0 ? $"+{pct}%" : $"{pct}%";
        }

        return $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='en-US'>" +
               $"<voice name='{cleanVoice}'><prosody pitch='+0Hz' rate='{rate}' volume='+0%'>{cleanText}</prosody></voice></speak>";
    }

    private static string ValidateWsEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return DefaultEndpoint;

        var trimmed = baseUrl.Trim();
        if (trimmed.IndexOfAny(['@', '?', '#']) >= 0
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != "ws" && uri.Scheme != "wss")
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new VoiceClientException("Edge TTS WebSocket endpoint URL is invalid.");
        }

        return trimmed.TrimEnd('/');
    }

    private static void ConfigureHeaders(ClientWebSocket ws)
    {
        var muid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        ws.Options.SetRequestHeader("Pragma", "no-cache");
        ws.Options.SetRequestHeader("Cache-Control", "no-cache");
        ws.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
        ws.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0");
        ws.Options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
        ws.Options.SetRequestHeader("Cookie", $"muid={muid};");
    }

    private static Task SendTextAsync(ClientWebSocket ws, string payload, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, endOfMessage: true, ct);

    private static string FormatEdgeTimestamp(DateTimeOffset utcNow) =>
        utcNow.UtcDateTime.ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'", CultureInfo.InvariantCulture);

    private static string StripControlChars(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is (>= '\x00' and <= '\x08') or '\x0B' or '\x0C' or (>= '\x0E' and <= '\x1F'))
                continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string EscapeXml(string value) =>
        value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);
}
