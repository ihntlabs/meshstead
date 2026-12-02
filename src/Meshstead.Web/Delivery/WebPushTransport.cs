using System.Net;
using System.Text.Json;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Meshstead.Delivery;

namespace Meshstead.Web.Delivery;

public sealed record WebPushPayload(string Title, string Body, string Url, string Tag, string Topic);

public enum WebPushSendOutcome
{
    Sent,
    Gone,
    TransientFailure,
    PermanentFailure,
}

public sealed record WebPushSendResult(WebPushSendOutcome Outcome, int? StatusCode = null, string? Reason = null);

public interface IWebPushTransport
{
    Task<WebPushSendResult> SendAsync(PushDevice device, WebPushPayload payload, CancellationToken ct);
}

/// <summary>Thrown on 429/5xx push service responses so Wolverine retries only that single device.</summary>
public sealed class WebPushTransientException(int? statusCode, string? reason)
    : Exception($"Web push transient failure ({statusCode}): {reason}");

/// <summary>Marks Web Push as an outbound <see cref="IDeliveryChannel"/> alongside future channels such as Telegram.</summary>
public sealed class WebPushChannel : IDeliveryChannel
{
    public const string Id = "web-push";
    public string ChannelId => Id;
}

/// <summary>
/// Sends encrypted RFC 8291 Web Push messages signed with VAPID keys using <see cref="PushServiceClient"/>.
/// Re-checks the push host allow-list immediately before every request and disables HTTP redirects.
/// </summary>
public sealed class WebPushTransport(IHttpClientFactory httpClients, VapidKeyStore vapidKeys, PublicUrl publicUrl) : IWebPushTransport
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    public Task<WebPushSendResult> SendAsync(PushDevice device, WebPushPayload payload, CancellationToken ct) =>
        SendWithClientAsync(httpClients.CreateClient("web-push"), device, payload, ct);

    internal async Task<WebPushSendResult> SendWithClientAsync(HttpClient client, PushDevice device, WebPushPayload payload, CancellationToken ct)
    {
        if (!PushEndpointPolicy.TryValidate(device.Endpoint, out _, out var err))
            return new WebPushSendResult(WebPushSendOutcome.PermanentFailure, null, err);

        var keys = await vapidKeys.GetOrCreateAsync(ct);
        var subject = publicUrl.Value.ToString().TrimEnd('/');
        var auth = new VapidAuthentication(keys.PublicKey, keys.PrivateKey) { Subject = subject };

        var sub = new PushSubscription { Endpoint = device.Endpoint };
        sub.SetKey(PushEncryptionKeyName.P256DH, device.P256dh);
        sub.SetKey(PushEncryptionKeyName.Auth, device.Auth);

        var json = JsonSerializer.Serialize(new
        {
            title = payload.Title,
            body = payload.Body,
            url = payload.Url,
            tag = payload.Tag,
        });

        var msg = new PushMessage(json)
        {
            Topic = payload.Topic,
            TimeToLive = 86400,
            Urgency = PushMessageUrgency.Normal,
        };

        client.Timeout = RequestTimeout;
        var pushClient = new PushServiceClient(client)
        {
            AutoRetryAfter = false,
            DefaultAuthenticationScheme = VapidAuthenticationScheme.Vapid,
        };

        try
        {
            await pushClient.RequestPushMessageDeliveryAsync(sub, msg, auth, VapidAuthenticationScheme.Vapid, ct);
            return new WebPushSendResult(WebPushSendOutcome.Sent, StatusCodes.Status201Created);
        }
        catch (PushServiceClientException e)
        {
            var status = (int)e.StatusCode;
            if (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                return new WebPushSendResult(WebPushSendOutcome.Gone, status, "Subscription gone");
            if (e.StatusCode == HttpStatusCode.TooManyRequests || status >= 500)
                return new WebPushSendResult(WebPushSendOutcome.TransientFailure, status, e.StatusCode.ToString());
            return new WebPushSendResult(WebPushSendOutcome.PermanentFailure, status, e.StatusCode.ToString());
        }
        catch (HttpRequestException e)
        {
            return new WebPushSendResult(WebPushSendOutcome.TransientFailure, null, e.GetType().Name);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WebPushSendResult(WebPushSendOutcome.TransientFailure, null, "Timeout");
        }
    }
}
