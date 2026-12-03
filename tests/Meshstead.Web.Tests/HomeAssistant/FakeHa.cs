using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Connections;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.HomeAssistant;

/// <summary>
/// The service on the local network that a connection reaches in the test host (a Home Assistant, say). The transport under test is the
/// production one (<see cref="GuardedConnectionTransport"/>: its handler, the real <see cref="GuardedConnector"/> and the host's
/// <see cref="GuardFloor"/>); only the lookup and the final dial are swapped. Names are answered by <see cref="Resolver"/>, and every
/// address the connector lets the handler dial is recorded in <see cref="Dialled"/> and lands on a small HTTP/1.1 server on loopback,
/// which keeps connections open, records each request with its <c>Authorization</c> header (<see cref="Requests"/>), and answers from a
/// script by path. Nothing leaves the machine. Reset by <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class FakeHa : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, Func<Stream, CancellationToken, Task<bool>>> _routes = new(StringComparer.Ordinal);
    private readonly Task _accepting;
    private long _bytesServed;

    public FakeHa()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    /// <summary>One request as it arrived: method, the <c>Host</c> header, path, the <c>Authorization</c> header (empty for none), and UTF-8 body.</summary>
    public sealed record Request(string Method, string Host, string Path, string Authorization, string Body = "", IReadOnlyDictionary<string, string>? Headers = null);

    public TestWebFetch.ScriptedResolver Resolver { get; } = new();

    /// <summary>Every address the connector let the handler dial, in order.</summary>
    public ConcurrentQueue<IPEndPoint> Dialled { get; } = new();

    public ConcurrentQueue<Request> Requests { get; } = new();

    /// <summary>Body bytes written by <see cref="Endless"/> routes.</summary>
    public long BytesServed => Interlocked.Read(ref _bytesServed);

    /// <summary>The production transport over the fake lookup and dial, held to <paramref name="floor"/> (the host's).</summary>
    public IConnectionTransport TransportOver(GuardFloor floor) =>
        new GuardedConnectionTransport(new GuardedConnector(Resolver, new HashSet<string>(), DialAsync, floor));

    public void Reset()
    {
        Resolver.Clear();
        Dialled.Clear();
        Requests.Clear();
        _routes.Clear();
        _dynamicRoutes.Clear();
        Interlocked.Exchange(ref _bytesServed, 0);
    }

    /// <summary>Answers <paramref name="path"/> with <paramref name="status"/> and a JSON body.</summary>
    public void Answer(string path, int status, string json) => Answer(path, status, Encoding.UTF8.GetBytes(json));

    public void Answer(string path, int status, byte[] body) =>
        _routes[path] = async (s, ct) =>
        {
            await WriteHeadAsync(s, status, $"Content-Type: application/json\r\nContent-Length: {body.Length}\r\n", ct);
            await s.WriteAsync(body, ct);
            return true;
        };

    public void Handle(string path, Func<Request, (int Status, string ExtraHeaders, byte[] Body)> handler) =>
        _dynamicRoutes[path] = async (req, s, ct) =>
        {
            var (status, extraHeaders, body) = handler(req);
            await WriteHeadAsync(s, status, $"{extraHeaders}Content-Length: {body.Length}\r\n", ct);
            if (body.Length > 0) await s.WriteAsync(body, ct);
            return true;
        };

    private readonly ConcurrentDictionary<string, Func<Request, Stream, CancellationToken, Task<bool>>> _dynamicRoutes = new(StringComparer.Ordinal);

    public void Redirect(string path, string location) =>
        _routes[path] = async (s, ct) =>
        {
            await WriteHeadAsync(s, 302, $"Location: {location}\r\nContent-Length: 0\r\n", ct);
            return true;
        };

    /// <summary>An answer that never ends: its body is written, with no length, until the reader goes away.</summary>
    public void Endless(string path) =>
        _routes[path] = async (s, ct) =>
        {
            await WriteHeadAsync(s, 200, "Content-Type: application/json\r\nConnection: close\r\n", ct);
            var block = Encoding.ASCII.GetBytes(new string('a', 64 * 1024));
            // A ceiling, so a reader that never stops fails its test instead of filling the memory.
            while (BytesServed < 64L * 1024 * 1024)
            {
                await s.WriteAsync(block, ct);
                Interlocked.Add(ref _bytesServed, block.Length);
            }
            return false;
        };

    private static Task WriteHeadAsync(Stream s, int status, string headers, CancellationToken ct) =>
        s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(HttpStatusCode)status}\r\n{headers}\r\n"), ct).AsTask();

    private async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        Dialled.Enqueue(endpoint);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)_listener.LocalEndpoint).Port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    // Requests one after another on the same connection, until the client closes it or a route ends it: a client that reused
    // connections would send its second request here, without dialling again.
    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            while (await ReadRequestAsync(stream, _stop.Token) is { } request)
            {
                Requests.Enqueue(request);
                var keepOpen = _dynamicRoutes.TryGetValue(request.Path, out var dyn)
                    ? await dyn(request, stream, _stop.Token)
                    : _routes.TryGetValue(request.Path, out var route)
                        ? await route(stream, _stop.Token)
                        : await NotFoundAsync(stream, _stop.Token);
                if (!keepOpen) return;
            }
        }
        catch (Exception)
        {
            // The reader went away (as it should, past its limit), or the server is stopping.
        }
    }

    private static async Task<bool> NotFoundAsync(Stream s, CancellationToken ct)
    {
        await WriteHeadAsync(s, 404, "Content-Length: 0\r\n", ct);
        return true;
    }

    private static async Task<Request?> ReadRequestAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < 64 * 1024)
        {
            if (await stream.ReadAsync(one, ct) == 0) return null;
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^1] == '\n' && bytes[^2] == '\r' && bytes[^3] == '\n' && bytes[^4] == '\r') break;
        }
        var lines = Encoding.ASCII.GetString([.. bytes]).Split("\r\n");
        var (method, path) = lines[0].Split(' ') is [var m, var p, ..] ? (m, p) : ("", "");
        string Header(string name) => lines.Skip(1).Select(l => l.Split(':', 2))
            .Where(kv => kv.Length == 2 && kv[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv[1].Trim()).FirstOrDefault() ?? "";
        // A body is read into memory so callers can assert service payloads while leaving the stream aligned.
        var bodyText = "";
        if (int.TryParse(Header("Content-Length"), out var length) && length > 0)
        {
            var buf = new byte[length];
            await stream.ReadExactlyAsync(buf, ct);
            bodyText = Encoding.UTF8.GetString(buf);
        }
        var allHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            if (line.Split(':', 2) is [var k, var v])
                allHeaders[k.Trim()] = v.Trim();
        }
        return new Request(method, Header("Host"), path, Header("Authorization"), bodyText, allHeaders);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _accepting; } catch (Exception) { }
        _stop.Dispose();
    }
}
