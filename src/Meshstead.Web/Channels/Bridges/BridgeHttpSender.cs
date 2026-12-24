using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Meshstead.Channels;
using Meshstead.Tools;

namespace Meshstead.Web.Channels.Bridges;

/// <summary>Response summary from one outbound <c>bridge-v1</c> HTTP POST.</summary>
public sealed record BridgeHttpResponse(int StatusCode, string? Body, TimeSpan Latency);

/// <summary>Sends signed <c>bridge-v1</c> JSON payloads over HTTP/HTTPS with SSRF protection.</summary>
public interface IBridgeHttpSender
{
    Task<BridgeHttpResponse> PostJsonAsync(
        Uri uri,
        bool allowPrivateNetwork,
        byte[] rawBody,
        string signatureHeader,
        CancellationToken ct);
}

/// <summary>
/// Default <see cref="IBridgeHttpSender"/> enforcing <c>http</c>/<c>https</c>, no automatic redirects,
/// no ambient proxy bypass, single-shot DNS resolution with IP pinning, and <see cref="GuardFloor"/> /
/// <see cref="UrlGuard"/> checks (allowing loopback/private ranges only when <c>allowPrivateNetwork</c> is true,
/// while always blocking cloud metadata addresses).
/// </summary>
public sealed class GuardedBridgeHttpSender : IBridgeHttpSender, IDisposable
{
    private const int MaxResponseBytes = 16_384;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private static readonly IPAddress[] MetadataAddresses =
    [
        IPAddress.Parse("169.254.169.254"),
        IPAddress.Parse("100.100.100.200"),
        IPAddress.Parse("168.63.129.16"),
        IPAddress.Parse("fd00:ec2::254"),
        IPAddress.Parse("fd00:ec2::23"),
        IPAddress.Parse("fd20:ce::254"),
        IPAddress.Parse("fd00:c1::a9fe:a9fe"),
    ];

    private readonly IHostResolver _resolver;
    private readonly GuardFloor _floor;
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>> _dial;
    private readonly HttpClient _publicClient;
    private readonly HttpClient _privateClient;

    public GuardedBridgeHttpSender(
        GuardFloor floor,
        IHostResolver? resolver = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? dial = null)
    {
        _floor = floor;
        _resolver = resolver ?? new DnsHostResolver();
        _dial = dial ?? GuardedConnector.DialAsync;
        _publicClient = CreateClient(allowPrivateNetwork: false);
        _privateClient = CreateClient(allowPrivateNetwork: true);
    }

    public async Task<BridgeHttpResponse> PostJsonAsync(
        Uri uri,
        bool allowPrivateNetwork,
        byte[] rawBody,
        string signatureHeader,
        CancellationToken ct)
    {
        var urlError = ChannelBridgeRules.ValidateOutboundUrl(uri.ToString());
        if (urlError is not null)
            throw new FetchRefusedException(urlError, FetchRefusal.Local);

        var client = allowPrivateNetwork ? _privateClient : _publicClient;
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.TryAddWithoutValidation(ChannelBridgeRules.ProtocolHeader, ChannelBridgeRules.ProtocolVersion);
        request.Headers.TryAddWithoutValidation(ChannelBridgeRules.SignatureHeader, signatureHeader);
        request.Content = new ByteArrayContent(rawBody);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        var sw = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        var body = await ReadBoundedTextAsync(response.Content, MaxResponseBytes, timeoutCts.Token);
        sw.Stop();
        return new BridgeHttpResponse((int)response.StatusCode, body, sw.Elapsed);
    }

    /// <summary>
    /// Validates every resolved address for <paramref name="host"/> against <see cref="GuardFloor"/> and
    /// <see cref="UrlGuard"/>. Exposed internally for unit testing SSRF policy without live sockets.
    /// </summary>
    internal async Task<IPAddress[]> ResolveAndValidateAsync(string host, bool allowPrivateNetwork, CancellationToken ct)
    {
        var name = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        IPAddress[] addresses = IPAddress.TryParse(name, out var literal)
            ? [literal]
            : await _resolver.ResolveAsync(name, ct);

        if (addresses.Length == 0)
            throw new FetchRefusedException($"{host} has no DNS address.", FetchRefusal.NoAddress);

        foreach (var raw in addresses)
        {
            var addr = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
            if (IsCloudMetadata(addr))
                throw new FetchRefusedException($"{host} resolves to a blocked cloud metadata address.", FetchRefusal.Local, floor: true);

            if (!allowPrivateNetwork)
            {
                if (_floor.Refuses(addr))
                    throw new FetchRefusedException($"{host} resolves to a blocked local or special address.", FetchRefusal.Local, floor: true);
                if (!UrlGuard.IsPublic(addr))
                    throw new FetchRefusedException($"{host} resolves to a private or non-public address. Enable 'Allow private network' only for trusted LAN/localhost bridges.", FetchRefusal.Local);
            }
            else
            {
                if (!IsAllowedPrivateAddress(addr))
                    throw new FetchRefusedException($"{host} resolves to a non-unicast or link-local address.", FetchRefusal.Local, floor: true);
            }
        }

        return addresses;
    }

    private HttpClient CreateClient(bool allowPrivateNetwork)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                var addresses = await ResolveAndValidateAsync(context.DnsEndPoint.Host, allowPrivateNetwork, ct);
                Exception? last = null;
                foreach (var address in addresses)
                {
                    var target = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
                    try
                    {
                        return await _dial(new IPEndPoint(target, context.DnsEndPoint.Port), ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        last = ex;
                    }
                }
                throw last!;
            },
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static bool IsCloudMetadata(IPAddress addr)
    {
        if (MetadataAddresses.Contains(addr))
            return true;
        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = addr.GetAddressBytes();
            // Oracle Classic metadata range 192.0.0.0/24 and AWS/GCP/Azure link-local metadata 169.254.169.254
            return b[0] == 192 && b[1] == 0 && b[2] == 0;
        }
        return false;
    }

    private static bool IsAllowedPrivateAddress(IPAddress addr)
    {
        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = addr.GetAddressBytes();
            // Allow loopback (127/8), RFC1918, carrier-NAT, and public; refuse 0/8, link-local (169.254/16), multicast/reserved (224+).
            return b[0] != 0
                && !(b[0] == 169 && b[1] == 254)
                && b[0] < 224;
        }
        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (addr.ScopeId != 0)
                return false;
            // Allow ::1 (loopback), fc00::/7 (ULA), and 2000::/3 (global unicast). Refuse link-local, multicast, unspecified.
            if (IPAddress.IPv6Loopback.Equals(addr))
                return true;
            var b = addr.GetAddressBytes();
            return (b[0] & 0xE0) == 0x20 || (b[0] & 0xFE) == 0xFC;
        }
        return false;
    }

    private static async Task<string?> ReadBoundedTextAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[Math.Min(4096, maxBytes)];
        using var ms = new MemoryStream();
        var total = 0;
        while (total < maxBytes)
        {
            var remaining = maxBytes - total;
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct);
            if (read == 0)
                break;
            ms.Write(buffer, 0, read);
            total += read;
        }
        return total == 0 ? null : System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Dispose()
    {
        _publicClient.Dispose();
        _privateClient.Dispose();
    }
}
