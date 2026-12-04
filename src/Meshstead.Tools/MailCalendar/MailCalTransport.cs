using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Meshstead.Connections;
using Meshstead.Tools;

namespace Meshstead.MailCalendar;

/// <summary>
/// Network transport factory for mail and calendar providers: guarded HTTP clients and guarded TCP/TLS streams (for IMAP/SMTP).
/// Tests can replace this interface cleanly without touching real sockets or external networks.
/// </summary>
public interface IMailCalTransport
{
    HttpClient CreateHttpClient(IReadOnlyList<ApprovedDestination> destinations);

    Task<Stream> ConnectTcpAsync(string host, int port, bool useTls, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct);

    Task<Stream> UpgradeToTlsAsync(Stream plainStream, string targetHost, CancellationToken ct);
}

/// <summary>
/// Production transport enforcing Meshstead's <see cref="GuardFloor"/> and <see cref="ApprovedDestination"/> pinning for both
/// HTTP (JMAP, CalDAV, Google REST) and <see cref="TcpClient"/>/<see cref="SslStream"/> (IMAP, SMTP).
/// </summary>
public sealed class GuardedMailCalTransport(IHostResolver resolver, GuardFloor floor) : IMailCalTransport
{
    public static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(30);

    public HttpClient CreateHttpClient(IReadOnlyList<ApprovedDestination> destinations)
    {
        var connector = new GuardedConnector(resolver, new HashSet<string>(), GuardedConnector.DialAsync, floor);
        var handler = GuardedConnectionTransport.CreateHandler(connector, destinations);
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = HttpTimeout,
            MaxResponseContentBufferSize = ConnectionAccess.MaxResponseBytes,
        };
    }

    public async Task<Stream> ConnectTcpAsync(string host, int port, bool useTls, IReadOnlyList<ApprovedDestination> destinations, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var normal = GuardedConnector.NormaliseHost(host)
            ?? throw new FetchRefusedException($"{host} is not a valid host name.", FetchRefusal.NoAddress);

        IPAddress[] addresses = IPAddress.TryParse(normal, out var literal)
            ? [literal]
            : await resolver.ResolveAsync(normal, ct);
        if (addresses.Length == 0)
            throw new FetchRefusedException($"{host} has no address.", FetchRefusal.NoAddress);

        var onFloor = addresses.Any(floor.Refuses);
        if (onFloor)
            throw new FetchRefusedException($"{host}:{port} is a special or local machine address that cannot be reached.", FetchRefusal.Local, floor: true);

        var listed = destinations.FirstOrDefault(d => d.Host == normal && d.Port == port);
        if (listed is not null)
        {
            if (addresses.Any(a => !listed.Addresses.Contains(Reach.Standard(a))))
                throw new FetchRefusedException($"{host}:{port} is not at an address it was allowed at.", FetchRefusal.Local);
        }
        else if (!addresses.All(UrlGuard.IsPublic))
        {
            throw new FetchRefusedException($"{host} is on the local network and has not been allowed by an admin.", FetchRefusal.Local);
        }

        Exception? last = null;
        foreach (var addr in addresses)
        {
            var target = addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
            var tcp = new TcpClient(target.AddressFamily) { NoDelay = true };
            try
            {
                await tcp.ConnectAsync(target, port, ct);
                Stream stream = tcp.GetStream();
                if (!useTls) return stream;

                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                try
                {
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct);
                    return ssl;
                }
                catch
                {
                    await ssl.DisposeAsync();
                    throw;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                tcp.Dispose();
                last = e;
            }
        }
        throw last!;
    }

    public async Task<Stream> UpgradeToTlsAsync(Stream plainStream, string targetHost, CancellationToken ct)
    {
        var ssl = new SslStream(plainStream, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = targetHost }, ct);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync();
            throw;
        }
    }
}
