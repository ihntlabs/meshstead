using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.Channels.Discord;

/// <summary>
/// Pure .NET <see cref="ClientWebSocket"/> implementation of Discord Gateway v10 (DM intents, heartbeat, Identify/Resume).
/// </summary>
public sealed class DiscordGatewayClient : IDiscordGatewayClient
{
    // DIRECT_MESSAGES (1 << 12) delivers full DM message content without privileged intents.
    public const int DirectMessageIntents = 1 << 12;
    private const int MaxPayloadBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task RunSessionAsync(
        string token,
        string gatewayUrl,
        DiscordGatewaySessionState sessionState,
        Func<DiscordGatewayReady, Task> onReady,
        Func<DiscordMessage, string?, Task> onMessage,
        Func<DiscordInteraction, Task> onInteraction,
        CancellationToken ct)
    {
        var connectBase = !string.IsNullOrWhiteSpace(sessionState.SessionId) && !string.IsNullOrWhiteSpace(sessionState.ResumeGatewayUrl)
            ? sessionState.ResumeGatewayUrl!
            : gatewayUrl;
        var wsUri = BuildGatewayUri(connectBase);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("User-Agent", "DiscordBot (https://meshstead.local, 1.0)");
        await ws.ConnectAsync(wsUri, ct);

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var sendLock = new SemaphoreSlim(1, 1);
        Task? heartbeatTask = null;
        var heartbeatAcked = true;

        async Task SendPayloadAsync(object payload, CancellationToken tokenCt)
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            var bytes = Encoding.UTF8.GetBytes(json);
            await sendLock.WaitAsync(tokenCt);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, tokenCt);
            }
            finally
            {
                sendLock.Release();
            }
        }

        async Task SendHeartbeatAsync(CancellationToken tokenCt)
        {
            await SendPayloadAsync(new { op = 1, d = sessionState.LastSequence }, tokenCt);
        }

        try
        {
            while (ws.State == WebSocketState.Open && !sessionCts.IsCancellationRequested)
            {
                var raw = await ReceiveTextAsync(ws, sessionCts.Token);
                if (raw is null)
                    break;

                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (!root.TryGetProperty("op", out var opProp) || !opProp.TryGetInt32(out var op))
                    continue;

                if (root.TryGetProperty("s", out var seqProp) && seqProp.ValueKind == JsonValueKind.Number && seqProp.TryGetInt64(out var seq))
                    sessionState.LastSequence = seq;

                switch (op)
                {
                    case 10: // Hello
                    {
                        var intervalMs = 41250;
                        if (root.TryGetProperty("d", out var dProp)
                            && dProp.TryGetProperty("heartbeat_interval", out var hbProp)
                            && hbProp.TryGetInt32(out var parsedInterval)
                            && parsedInterval > 0)
                        {
                            intervalMs = parsedInterval;
                        }

                        if (heartbeatTask is null)
                        {
                            heartbeatTask = Task.Run(async () =>
                            {
                                var initialDelay = Math.Max(500, intervalMs / 2);
                                await Task.Delay(initialDelay, sessionCts.Token);
                                while (!sessionCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                                {
                                    if (!heartbeatAcked)
                                    {
                                        ws.Abort();
                                        break;
                                    }
                                    heartbeatAcked = false;
                                    await SendHeartbeatAsync(sessionCts.Token);
                                    await Task.Delay(intervalMs, sessionCts.Token);
                                }
                            }, sessionCts.Token);
                        }

                        if (!string.IsNullOrWhiteSpace(sessionState.SessionId) && sessionState.LastSequence is not null)
                        {
                            await SendPayloadAsync(new
                            {
                                op = 6,
                                d = new
                                {
                                    token,
                                    session_id = sessionState.SessionId,
                                    seq = sessionState.LastSequence.Value,
                                },
                            }, sessionCts.Token);
                        }
                        else
                        {
                            await SendPayloadAsync(new
                            {
                                op = 2,
                                d = new
                                {
                                    token,
                                    intents = DirectMessageIntents,
                                    properties = new
                                    {
                                        os = "linux",
                                        browser = "meshstead",
                                        device = "meshstead",
                                    },
                                },
                            }, sessionCts.Token);
                        }
                        break;
                    }

                    case 11: // Heartbeat ACK
                        heartbeatAcked = true;
                        break;

                    case 1: // Heartbeat Request
                        await SendHeartbeatAsync(sessionCts.Token);
                        break;

                    case 7: // Reconnect
                        return;

                    case 9: // Invalid Session
                    {
                        var resumable = root.TryGetProperty("d", out var dProp) && dProp.ValueKind == JsonValueKind.True;
                        if (!resumable)
                            sessionState.Reset();
                        return;
                    }

                    case 0: // Dispatch
                    {
                        var eventName = root.TryGetProperty("t", out var tProp) ? tProp.GetString() : null;
                        if (!root.TryGetProperty("d", out var dataProp) || string.IsNullOrEmpty(eventName))
                            break;

                        if (eventName == "READY")
                        {
                            var ready = dataProp.Deserialize<DiscordGatewayReady>(JsonOptions);
                            if (ready is not null)
                            {
                                sessionState.SessionId = ready.SessionId;
                                if (!string.IsNullOrWhiteSpace(ready.ResumeGatewayUrl))
                                    sessionState.ResumeGatewayUrl = ready.ResumeGatewayUrl;
                                if (!string.IsNullOrWhiteSpace(ready.User?.Id))
                                    sessionState.BotUserId = ready.User.Id;
                                await onReady(ready);
                            }
                        }
                        else if (eventName == "MESSAGE_CREATE")
                        {
                            var msg = dataProp.Deserialize<DiscordMessage>(JsonOptions);
                            if (msg is not null)
                                await onMessage(msg, sessionState.BotUserId);
                        }
                        else if (eventName == "INTERACTION_CREATE")
                        {
                            var interaction = dataProp.Deserialize<DiscordInteraction>(JsonOptions);
                            if (interaction is not null)
                                await onInteraction(interaction);
                        }
                        break;
                    }
                }
            }

            if (ws.CloseStatus is { } closeStatus)
            {
                var code = (int)closeStatus;
                if (code is 4004 or 4010 or 4011 or 4012 or 4013 or 4014)
                    throw new InvalidOperationException($"Discord Gateway closed with non-recoverable code {code}.");
            }
        }
        finally
        {
            await sessionCts.CancelAsync();
            if (heartbeatTask is not null)
            {
                try { await heartbeatTask; } catch { /* cancelled on shutdown */ }
            }
        }
    }

    internal static Uri BuildGatewayUri(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.Contains('?', StringComparison.Ordinal))
            return new Uri(trimmed, UriKind.Absolute);
        return new Uri($"{trimmed}/?v=10&encoding=json", UriKind.Absolute);
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (ws.State == WebSocketState.CloseReceived)
                {
                    try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); }
                    catch { /* ignore close handshake errors */ }
                }
                return null;
            }

            if (result.Count > 0)
            {
                if (ms.Length + result.Count > MaxPayloadBytes)
                    throw new InvalidDataException("Discord Gateway frame exceeded 4 MiB limit.");
                ms.Write(buffer, 0, result.Count);
            }

            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }
}
