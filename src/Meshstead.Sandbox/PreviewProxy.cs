using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

/// <summary>
/// SPIKE (spike/dev-workspace). <c>/v1/workspaces/{key}/preview/{port}/{**path}</c>: forwards one HTTP request to a port
/// inside a dev workspace's running container. This service (in Docker) has no route to a Podman container, so it
/// does not use the network at all: each connection is an exec of <c>socat - TCP:127.0.0.1:port</c> in the container,
/// as the sandbox user, whose stdin and stdout become the connection <see cref="HttpClient"/> speaks HTTP over. Only a
/// dev workspace's container, only one already running (a preview never starts one), only that container's loopback.
/// </summary>
static class PreviewProxy
{
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer", "Upgrade", "Proxy-Connection",
        "Proxy-Authorization", "Proxy-Authenticate", "Host", "Authorization",
    };
    // Cookie is passed on: the core has already removed Meshstead's own (meshstead.*), and the app's are its business.

    public static void Map(RouteGroupBuilder v1) =>
        v1.Map("/workspaces/{key}/preview/{port:int}/{**path}", Handle);

    private static async Task Handle(HttpContext ctx, string key, int port, string? path)
    {
        var settings = ctx.RequestServices.GetRequiredService<IOptions<SandboxSettings>>().Value;
        var runner = ctx.RequestServices.GetService<PodmanSandboxRunner>();
        var docker = ctx.RequestServices.GetService<IDockerClient>();
        var log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Meshstead.Sandbox.Preview");
        var ct = ctx.RequestAborted;

        if (!WorkspaceKey.IsValid(key) || !settings.IsDev(key)) { ctx.Response.StatusCode = 404; return; }
        if (port is < 1024 or > 65535) { ctx.Response.StatusCode = 400; return; }
        if (runner is null || docker is null) { ctx.Response.StatusCode = 501; return; }

        var id = await runner.Containers.RunningIdAsync(key, ct);
        if (id is null)
        {
            await Text(ctx, 502, "The workspace is not running. Ask the agent to start its server again.");
            return;
        }

        using var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (_, token) => await OpenAsync(docker, id, port, token),
        };
        using var client = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(new HttpMethod(ctx.Request.Method),
            $"http://localhost:{port}/{path}{ctx.Request.QueryString}");
        if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
            request.Content = new StreamContent(ctx.Request.Body);
        foreach (var (name, values) in ctx.Request.Headers)
        {
            if (Dropped.Contains(name)) continue;
            if (!request.Headers.TryAddWithoutValidation(name, values.ToArray()))
                request.Content?.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        // Dev servers (Vite) refuse a Host they don't know; localhost is always allowed.
        request.Headers.Host = $"localhost:{port}";

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogInformation("Preview of port {Port} in {Workspace} failed: {ExceptionType}", port, key, e.GetType().Name);
            await Text(ctx, 502, $"Nothing answered on port {port} in the workspace. Is the server running, bound to 0.0.0.0?");
            return;
        }
        using (response)
        {
            ctx.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
                if (!Dropped.Contains(name)) ctx.Response.Headers[name] = values.ToArray();
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            await body.CopyToAsync(ctx.Response.Body, ct);
        }
    }

    private static async Task Text(HttpContext ctx, int status, string text)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync(text + "\n");
    }

    private static async Task<Stream> OpenAsync(IDockerClient docker, string id, int port, CancellationToken ct)
    {
        var exec = await docker.Exec.CreateContainerExecAsync(id, new ContainerExecCreateParameters
        {
            AttachStdin = true,
            AttachStdout = true,
            AttachStderr = true,
            User = SealFlags.User,
            Cmd = ["socat", "-", $"TCP:127.0.0.1:{port}"],
        }, ct);
        var stream = await docker.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters(), ct);
        return new ExecStream(stream);
    }

    /// <summary>An exec's stdin and stdout as one duplex stream; its stderr (socat's complaints) is dropped.</summary>
    private sealed class ExecStream(MultiplexedStream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var array = new byte[buffer.Length];
            while (true)
            {
                var read = await inner.ReadOutputAsync(array, 0, array.Length, ct);
                if (read.EOF || read.Count == 0) return 0;
                if (read.Target == MultiplexedStream.TargetStream.StandardError) continue;
                array.AsMemory(0, read.Count).CopyTo(buffer);
                return read.Count;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            await inner.WriteAsync(buffer.ToArray(), 0, buffer.Length, ct);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            inner.WriteAsync(buffer, offset, count, ct);

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
