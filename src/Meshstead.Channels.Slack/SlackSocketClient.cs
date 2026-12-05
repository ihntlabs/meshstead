using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.Channels.Slack;

/// <summary>
/// Pure .NET <see cref="ClientWebSocket"/> implementation of Slack Socket Mode.
/// </summary>
public sealed class SlackSocketClient : ISlackSocketClient
{
    private const int MaxPayloadBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task RunSessionAsync(
        string socketUrl,
        Func<Task> onHello,
        Func<SlackMessageEvent, Task> onMessage,
        Func<SlackInteractionPayload, Task> onInteraction,
        Func<SlackSlashCommandPayload, Task> onSlashCommand,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(socketUrl, UriKind.Absolute, out var wsUri)
            || (wsUri.Scheme != Uri.UriSchemeWss && wsUri.Scheme != Uri.UriSchemeWs))
        {
            throw new InvalidOperationException("Invalid Slack Socket Mode WebSocket URL.");
        }

        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        await ws.ConnectAsync(wsUri, ct);

        using var sendLock = new SemaphoreSlim(1, 1);

        async Task AckEnvelopeAsync(string envelopeId, CancellationToken tokenCt)
        {
            var json = JsonSerializer.Serialize(new { envelope_id = envelopeId }, JsonOptions);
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

        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var raw = await ReceiveTextAsync(ws, ct);
                if (raw is null)
                    break;

                SlackSocketEnvelope? envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<SlackSocketEnvelope>(raw, JsonOptions);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (envelope is null || string.IsNullOrWhiteSpace(envelope.Type))
                    continue;

                // Always acknowledge envelope_id immediately (Slack requires ack within 3 seconds).
                if (!string.IsNullOrWhiteSpace(envelope.EnvelopeId))
                    await AckEnvelopeAsync(envelope.EnvelopeId, ct);

                switch (envelope.Type)
                {
                    case "hello":
                        await onHello();
                        break;

                    case "disconnect":
                        return;

                    case "events_api":
                        if (envelope.Payload is { } evtPayload)
                        {
                            try
                            {
                                var cb = evtPayload.Deserialize<SlackEventCallbackPayload>(JsonOptions);
                                if (cb?.Event is not null)
                                    await onMessage(cb.Event);
                            }
                            catch (JsonException)
                            {
                                // Ignore malformed inner event payload.
                            }
                        }
                        break;

                    case "interactive":
                        if (envelope.Payload is { } interPayload)
                        {
                            try
                            {
                                var interaction = interPayload.Deserialize<SlackInteractionPayload>(JsonOptions);
                                if (interaction is not null)
                                    await onInteraction(interaction);
                            }
                            catch (JsonException)
                            {
                                // Ignore malformed inner interaction payload.
                            }
                        }
                        break;

                    case "slash_commands":
                        if (envelope.Payload is { } slashPayload)
                        {
                            try
                            {
                                var slash = slashPayload.Deserialize<SlackSlashCommandPayload>(JsonOptions);
                                if (slash is not null)
                                    await onSlashCommand(slash);
                            }
                            catch (JsonException)
                            {
                                // Ignore malformed inner slash command payload.
                            }
                        }
                        break;
                }
            }
        }
        finally
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", CancellationToken.None);
                }
                catch
                {
                    // Ignore close handshake errors on teardown.
                }
            }
        }
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;

            if (ms.Length + result.Count > MaxPayloadBytes)
                throw new InvalidOperationException("Slack Socket Mode payload exceeded maximum allowed size.");

            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}
