using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Tools;

namespace Meshstead.Web.Tests;

/// <summary>
/// The web the test host's <c>web_fetch</c> sees. It is the production handler and the production guard; only the
/// lookup and the final dial are swapped. Names are answered by <see cref="Resolver"/>, and every connection the
/// guard lets through lands on <see cref="Web"/>, a small HTTP server on loopback. Nothing leaves the machine.
/// Reset by <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class TestWebFetch : IWebFetchTransport, IAsyncDisposable
{
    private readonly HttpMessageInvoker _invoker;

    public TestWebFetch()
    {
        _invoker = NewInvoker();
    }

    private HttpMessageInvoker NewInvoker() =>
        new(WebFetchTool.CreateHandler(new GuardedConnector(Resolver, new HashSet<string>(), DialAsync, GuardFloor.None)));

    public ScriptedResolver Resolver { get; } = new();
    public FakeWeb Web { get; } = new();

    /// <summary>Every address the guard let the handler dial, in order.</summary>
    public ConcurrentQueue<IPEndPoint> Dialled { get; } = new();

    public HttpMessageInvoker Create() => _invoker;

    public void Reset()
    {
        Resolver.Clear();
        Dialled.Clear();
        Web.Reset();
    }

    private async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        Dialled.Enqueue(endpoint);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, Web.Port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _invoker.Dispose();
        await Web.DisposeAsync();
    }

    /// <summary>Answers each name from a script. A name it has no answer for is not found, as DNS would say.</summary>
    public sealed class ScriptedResolver : IHostResolver
    {
        private readonly ConcurrentDictionary<string, IPAddress[]> _answers = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentQueue<string> Lookups { get; } = new();

        public void Answer(string host, params string[] addresses) => _answers[host] = [.. addresses.Select(IPAddress.Parse)];

        public void Clear()
        {
            _answers.Clear();
            Lookups.Clear();
        }

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Lookups.Enqueue(host);
            return _answers.TryGetValue(host, out var a) ? Task.FromResult(a) : throw new SocketException((int)SocketError.HostNotFound);
        }
    }

    /// <summary>
    /// A minimal HTTP/1.1 server on 127.0.0.1. It answers by the request's Host header and path, from routes a test
    /// sets, and closes every connection after one response. Unknown routes get a 404.
    /// </summary>
    public sealed class FakeWeb : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, Func<Stream, CancellationToken, Task>> _routes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Task _accepting;
        private long _bytesServed;

        public FakeWeb()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting = AcceptAsync();
        }

        public int Port { get; }

        /// <summary>Each request it received, as <c>"host path"</c>.</summary>
        public ConcurrentQueue<string> Requests { get; } = new();

        /// <summary>Body bytes written by <see cref="Endless"/> routes.</summary>
        public long BytesServed => Interlocked.Read(ref _bytesServed);

        public void Reset()
        {
            _routes.Clear();
            Requests.Clear();
            Interlocked.Exchange(ref _bytesServed, 0);
        }

        public void Page(string host, string path, string? contentType, string body) => Page(host, path, contentType, Encoding.UTF8.GetBytes(body));

        public void Page(string host, string path, string? contentType, byte[] body) =>
            _routes[host + " " + path] = async (s, ct) =>
            {
                await WriteHeadAsync(s, "200 OK", contentType, body.Length, ct);
                await s.WriteAsync(body, ct);
            };

        public void Status(string host, string path, string status) =>
            _routes[host + " " + path] = (s, ct) => WriteHeadAsync(s, status, "text/plain", 0, ct);

        /// <summary>A site that accepts the connection, reads the request and closes it without a word.</summary>
        public void Close(string host, string path) =>
            _routes[host + " " + path] = (_, _) => Task.CompletedTask;

        /// <summary>A site that answers 200 and promises more body than it sends, then closes: it did answer.</summary>
        public void CutShort(string host, string path, string contentType, string body) =>
            _routes[host + " " + path] = async (s, ct) =>
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                await WriteHeadAsync(s, "200 OK", contentType, bytes.Length + 1_000, ct);
                await s.WriteAsync(bytes, ct);
            };

        public void Redirect(string host, string path, string location, int status = 302) =>
            _routes[host + " " + path] = (s, ct) => WriteHeadAsync(s, $"{status} Redirect", null, 0, ct, $"Location: {location}\r\n");

        /// <summary>A page that never ends: its body is written until the reader goes away.</summary>
        public void Endless(string host, string path, string contentType) =>
            _routes[host + " " + path] = async (s, ct) =>
            {
                await WriteHeadAsync(s, "200 OK", contentType, length: null, ct);
                var block = Encoding.ASCII.GetBytes(new string('a', 64 * 1024));
                // A ceiling, so a broken reader fails its test instead of filling the disk or the memory.
                while (BytesServed < 512L * 1024 * 1024)
                {
                    await s.WriteAsync(block, ct);
                    Interlocked.Add(ref _bytesServed, block.Length);
                }
            };

        private static Task WriteHeadAsync(Stream s, string status, string? contentType, long? length, CancellationToken ct, string extra = "")
        {
            var head = new StringBuilder($"HTTP/1.1 {status}\r\n");
            if (contentType is not null) head.Append($"Content-Type: {contentType}\r\n");
            if (length is { } n) head.Append($"Content-Length: {n}\r\n");
            head.Append(extra).Append("Connection: close\r\n\r\n");
            return s.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct).AsTask();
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

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var (host, path) = await ReadRequestAsync(stream, _stop.Token);
                Requests.Enqueue(host + " " + path);
                if (_routes.TryGetValue(host + " " + path, out var route))
                    await route(stream, _stop.Token);
                else
                    await WriteHeadAsync(stream, "404 Not Found", "text/plain", 0, _stop.Token);
            }
            catch (Exception)
            {
                // The reader went away (as it should, past its limit), or the server is stopping.
            }
        }

        private static async Task<(string Host, string Path)> ReadRequestAsync(Stream stream, CancellationToken ct)
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            while (bytes.Count < 64 * 1024)
            {
                if (await stream.ReadAsync(one, ct) == 0) break;
                bytes.Add(one[0]);
                if (bytes.Count >= 4 && bytes[^1] == '\n' && bytes[^2] == '\r' && bytes[^3] == '\n' && bytes[^4] == '\r') break;
            }
            var lines = Encoding.ASCII.GetString([.. bytes]).Split("\r\n");
            var path = lines[0].Split(' ') is [_, var p, ..] ? p : "";
            var host = lines.Skip(1).Select(l => l.Split(':', 2)).Where(kv => kv.Length == 2 && kv[0].Trim().Equals("Host", StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv[1].Trim()).FirstOrDefault() ?? "";
            var colon = host.LastIndexOf(':');
            if (colon > 0 && !host.EndsWith(']')) host = host[..colon];
            return (host, path);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _accepting; } catch (Exception) { }
            _stop.Dispose();
        }
    }
}
