using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Shared one-time pairing-code exchange helper used by both CLI <c>meshstead-node pair</c>
/// and <c>meshstead-node run --ui-bridge</c>.
/// </summary>
public static class NodePairClient
{
    public sealed record ExchangeOutcome(bool Ok, NodeCredentials? Credentials = null, string? Error = null);

    public static Task<ExchangeOutcome> ExchangeAsync(
        string serverUrl,
        string code,
        string? deviceName,
        CancellationToken ct = default) =>
        ExchangeAsync(serverUrl, code, deviceName, allowInsecureHttp: false, ct);

    public static async Task<ExchangeOutcome> ExchangeAsync(
        string serverUrl,
        string code,
        string? deviceName,
        bool allowInsecureHttp,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(code))
            return new ExchangeOutcome(false, Error: "Server URL and pairing code are required.");

        if (!Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new ExchangeOutcome(false, Error: "Server URL must be an absolute http:// or https:// address.");

        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !uri.IsLoopback && !allowInsecureHttp)
        {
            return new ExchangeOutcome(
                false,
                Error: "Plain http:// pairing is only allowed for localhost. Use https://, or pass --insecure-http (or set MESHSTEAD_NODE_INSECURE_HTTP=1) on a trusted LAN.");
        }

        var exchangeUri = new Uri(uri.ToString().TrimEnd('/') + "/api/node/pair/exchange");
        var payload = new NodePairExchangeRequest(
            code.Trim(),
            string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim(),
            RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString(),
            SignalRNodeClient.ClientVersion);

        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, NodeProtocolJsonContext.Default.NodePairExchangeRequest);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(exchangeUri, content, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new ExchangeOutcome(false, Error: $"Could not reach {exchangeUri}: {ex.Message}");
        }

        var respBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errBody = Encoding.UTF8.GetString(respBytes);
            return new ExchangeOutcome(false, Error: $"Pairing failed ({(int)response.StatusCode}): {errBody}");
        }

        var exchanged = JsonSerializer.Deserialize(respBytes, NodeProtocolJsonContext.Default.NodePairExchangeResponse);
        if (exchanged is null || string.IsNullOrWhiteSpace(exchanged.Token))
            return new ExchangeOutcome(false, Error: "Server returned an invalid pairing response.");

        var normalizedServer = uri.ToString().TrimEnd('/');
        var credentials = new NodeCredentials(
            normalizedServer,
            string.IsNullOrWhiteSpace(exchanged.HubPath) ? NodeLimits.HubPath : exchanged.HubPath,
            exchanged.DeviceId,
            exchanged.DeviceName,
            exchanged.Token,
            exchanged.TokenPrefix,
            DateTimeOffset.UtcNow);

        return new ExchangeOutcome(true, Credentials: credentials);
    }
}
