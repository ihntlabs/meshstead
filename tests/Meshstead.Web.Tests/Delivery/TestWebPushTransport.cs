using System.Collections.Concurrent;
using Meshstead.Delivery;
using Meshstead.Web.Delivery;

namespace Meshstead.Web.Tests.Delivery;

public sealed record SentPush(Guid DeviceId, Guid PersonId, string Endpoint, WebPushPayload Payload);

public sealed class TestWebPushTransport : IWebPushTransport
{
    private readonly ConcurrentQueue<SentPush> _sent = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<WebPushSendResult>> _scriptedByEndpoint = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WebPushSendResult> _stickyByEndpoint = new(StringComparer.Ordinal);

    public IReadOnlyList<SentPush> Sent => _sent.ToList();

    public void ScriptResult(string endpoint, WebPushSendResult result) =>
        _stickyByEndpoint[endpoint] = result;

    public void ScriptSequence(string endpoint, params WebPushSendResult[] results)
    {
        var q = new ConcurrentQueue<WebPushSendResult>(results);
        _scriptedByEndpoint[endpoint] = q;
    }

    public void Reset()
    {
        _sent.Clear();
        _scriptedByEndpoint.Clear();
        _stickyByEndpoint.Clear();
    }

    public Task<WebPushSendResult> SendAsync(PushDevice device, WebPushPayload payload, CancellationToken ct)
    {
        _sent.Enqueue(new SentPush(device.Id, device.PersonId, device.Endpoint, payload));
        if (_scriptedByEndpoint.TryGetValue(device.Endpoint, out var queue) && queue.TryDequeue(out var next))
            return Task.FromResult(next);
        if (_stickyByEndpoint.TryGetValue(device.Endpoint, out var sticky))
            return Task.FromResult(sticky);
        return Task.FromResult(new WebPushSendResult(WebPushSendOutcome.Sent, 201));
    }
}
