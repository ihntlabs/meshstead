using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Meshstead.TestSupport;

/// <summary>
/// Which framing the next response loses its end to: a declared length cut short, a chunked stream with no terminating
/// chunk, or the whole response (the connection resets before a byte of the answer) - the raced outcome where the broker
/// answers its fixed 502, exercised deterministically instead of by machine speed.
/// </summary>
public enum GitResponseCut { Declared, Chunked, Headless }

/// <summary>
/// The provider side of the credential-brokered Git contract: a loopback Kestrel HTTPS server presenting a <c>github.com</c>
/// certificate under a test CA, serving real bare repositories through a CGI bridge to the host's <c>git http-backend</c>. A
/// private repository answers only the exact expected Basic credential; a public one answers with none. The bridge passes
/// <c>HTTP_CONTENT_ENCODING</c> and <c>GIT_PROTOCOL</c> through to the backend, so the negotiation counters are what the CGI
/// received, not merely what the client header carried. The server can rename a repository (the old path answers a same-provider
/// 301, as GitHub does) and can truncate its next response on demand. No real GitHub token: the credential is a made-up value the
/// rig chose. Missing <c>git</c> or <c>git http-backend</c> on the host is a failed fixture (an <see cref="InvalidOperationException"/>
/// with the sentence), never a skipped test.
/// </summary>
public sealed class TestGitServer : IAsyncDisposable
{
    /// <summary>The Git host's name.</summary>
    public const string Host = "github.com";

    /// <summary>The two API hosts, and a host of no provider's that the API redirects a download to.</summary>
    public const string ApiHost = "api.github.com", UploadsHost = "uploads.github.com", LogsHost = "logs.example.com";

    /// <summary>Every name in the certificate, and the only names the rig's resolver answers.</summary>
    public static IReadOnlyList<string> Hosts { get; } = [Host, ApiHost, UploadsHost, LogsHost];

    /// <summary>The most bytes one CGI answer is buffered whole; the suite's largest pack is a few MB.</summary>
    private const int MaxCgiBytes = 128 * 1024 * 1024;

    /// <summary>One smart-HTTP request as it arrived, for the credential sink scans and the negotiation counters.</summary>
    public sealed record Seen(
        string Method, string Path, string? Authorization, string? GitProtocol, string? ContentEncoding, string? Cookie,
        bool Chunked, int Status, long ResponseBytes);

    /// <summary>The counters a row snapshots before it acts, so a shared server can be asserted on per row.</summary>
    public sealed record Counters(int Requests, int Unauthorized, int ProtocolV2, int Gzip, int Chunked, long LargestPack);

    private readonly WebApplication _app;
    private readonly string _folder;
    private readonly string _repos;
    private readonly string _backend;
    private readonly string _wrapper;
    private readonly string _record;
    private readonly string _account;
    private readonly string _expected;
    private readonly HashSet<string> _public = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _renames = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly List<Seen> _seen = [];
    private int _unauthorized;
    private int _chunked;
    private long _largestPack;
    private GitResponseCut? _cut;

    private TestGitServer(WebApplication app, string folder, string repos, string backend, string wrapper, string record,
        string account, string expected)
    {
        _app = app;
        _folder = folder;
        _repos = repos;
        _backend = backend;
        _wrapper = wrapper;
        _record = record;
        _account = account;
        _expected = expected;
    }

    /// <summary>The CA's certificate, PEM: what a workspace command writes to trust this server over TLS.</summary>
    public string CaPem { get; private init; } = "";

    /// <summary>The CA's certificate: what the rig's upstream handler adds as its one custom trust root.</summary>
    public X509Certificate2 Ca { get; private init; } = null!;

    /// <summary>The provider's API, and the host it redirects downloads to.</summary>
    public TestGitHubApi Api { get; private init; } = null!;

    public int Port { get; private set; }

    /// <summary>Where the rig dials to reach this server over loopback.</summary>
    public IPEndPoint DialTo => new(IPAddress.Loopback, Port);

    /// <summary>Every request in arrival order.</summary>
    public IReadOnlyList<Seen> Requests
    {
        get { lock (_gate) return [.. _seen]; }
    }

    public Counters Snapshot()
    {
        var (protocolV2, gzip) = CgiNegotiation();
        lock (_gate)
            return new(_seen.Count, _unauthorized, protocolV2, gzip, _chunked, _largestPack);
    }

    /// <summary>
    /// What the CGI wrapper recorded as its own process environment - the protocol and coding the CGI backend actually
    /// received, not merely what the client's header carried. One two-line record per backend run.
    /// </summary>
    private (int ProtocolV2, int Gzip) CgiNegotiation()
    {
        if (!File.Exists(_record)) return (0, 0);
        var protocolV2 = 0;
        var gzip = 0;
        foreach (var line in File.ReadLines(_record))
        {
            if (line.Equals("GIT_PROTOCOL=version=2", StringComparison.Ordinal)) protocolV2++;
            else if (line.Equals("HTTP_CONTENT_ENCODING=gzip", StringComparison.Ordinal)) gzip++;
        }
        return (protocolV2, gzip);
    }

    /// <summary>The largest pack answer the server built (an upload- or receive-pack result body).</summary>
    public long LargestPack
    {
        get { lock (_gate) return _largestPack; }
    }

    /// <summary>The exact Basic value a private repository answers: <c>base64(account:token)</c>, the only credential ever expected.</summary>
    public string ExpectedAuthorization => $"Basic {_expected}";

    public static async Task<TestGitServer> StartAsync(string account, string token)
    {
        var find = await RunAsync("git", ["--exec-path"], TimeSpan.FromSeconds(15));
        if (find.Exit != 0)
            throw new InvalidOperationException("The credential-brokered Git fixture needs git on this host (git --exec-path failed).");
        var backend = Path.Combine(find.Stdout.Trim(), "git-http-backend");
        if (!File.Exists(backend))
            throw new InvalidOperationException(
                "The credential-brokered Git fixture needs git http-backend on this host (" + backend + " does not exist).");

        var certs = TestCertificates.For([.. Hosts]);
        var folder = Path.Join(Path.GetTempPath(), "msgit-" + Guid.NewGuid().ToString("N")[..12]);
        var repos = Path.Join(folder, "repos");
        Directory.CreateDirectory(repos);
        var record = Path.Join(folder, "cgi-record.txt");
        var wrapper = Path.Join(folder, "cgi-wrapper.sh");
        // The CGI bridge is a wrapper: it records the protocol and content coding its own process received - what the real
        // backend is about to run with - and then becomes the backend. The negotiation counters read this record, so they
        // prove receipt by the CGI, not merely the presence of a client header.
        await File.WriteAllTextAsync(wrapper,
            "#!/bin/sh\n"
            + "# TestGitServer's CGI wrapper: record what this process received, then run the real git http-backend.\n"
            + "printf 'GIT_PROTOCOL=%s\\nHTTP_CONTENT_ENCODING=%s\\n' \"${GIT_PROTOCOL-}\" \"${HTTP_CONTENT_ENCODING-}\" >> \"${CGI_RECORD}\"\n"
            + "exec \"${GIT_BACKEND_REAL}\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l =>
        {
            l.Protocols = HttpProtocols.Http1;
            l.UseHttps(certs.Server);
        }));
        var app = builder.Build();
        var server = new TestGitServer(app, folder, repos, backend, wrapper, record, account,
            Convert.ToBase64String(Encoding.ASCII.GetBytes(account + ":" + token)))
        { CaPem = certs.CaPem, Ca = certs.Ca, Api = new TestGitHubApi(token) };
        app.Run(server.HandleAsync);
        await app.StartAsync();
        server.Port = new Uri(app.Urls.Single()).Port;
        return server;
    }

    /// <summary>A new empty bare repository, private until <see cref="MakePublic"/>.</summary>
    public void NewRepo(string owner, string name)
    {
        var dir = RepoPath(owner, name);
        Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
        var init = RunAsync("git", ["init", "--bare", "--initial-branch=main", dir], TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        if (init.Exit != 0) throw new InvalidOperationException("git init --bare failed: " + init.Stderr);
    }

    /// <summary>Commits made on the host straight into the bare repository (the local file transport), as a seed a clone then sees.</summary>
    public void Seed(string owner, string name, IReadOnlyList<(string Path, string Text)> files)
    {
        var bare = RepoPath(owner, name);
        var work = Path.Join(_folder, "seed-" + Guid.NewGuid().ToString("N")[..8]);
        var clone = RunAsync("git", ["clone", "-q", bare, work], TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        if (clone.Exit != 0) throw new InvalidOperationException("git clone (seed) failed: " + clone.Stderr);
        try
        {
            foreach (var (path, text) in files)
            {
                var full = Path.Join(work, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            var add = RunAsync("git", ["-C", work, "add", "."], TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            if (add.Exit != 0) throw new InvalidOperationException("git add (seed) failed: " + add.Stderr);
            var commit = RunAsync("git", ["-C", work, "-c", "user.email=seed@example.test", "-c", "user.name=Seed", "commit", "-qm", "seed"],
                TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            if (commit.Exit != 0) throw new InvalidOperationException("git commit (seed) failed: " + commit.Stderr);
            var push = RunAsync("git", ["-C", work, "push", "-q", "origin", "HEAD:refs/heads/main"], TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            if (push.Exit != 0) throw new InvalidOperationException("git push (seed) failed: " + push.Stderr);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    /// <summary>The repository stops asking for a credential, as a public GitHub repository does.</summary>
    public void MakePublic(string owner, string name) => _public.Add(owner + "/" + name);

    /// <summary>The repository moves, as a GitHub rename: the old path answers a 301 to the same provider and host.</summary>
    public void Rename(string owner, string from, string to)
    {
        var source = RepoPath(owner, from);
        if (Directory.Exists(source)) Directory.Move(source, RepoPath(owner, to));
        _renames[owner + "/" + from] = to;
    }

    /// <summary>The next response loses its end: a declared length cut short, or a chunked stream with no terminating chunk.</summary>
    public void CutNext(GitResponseCut cut) => _cut = cut;

    private string RepoPath(string owner, string name) => Path.Join(_repos, owner, name);

    private async Task HandleAsync(HttpContext ctx)
    {
        if (ctx.Request.Host.Host != Host)
        {
            await Api.HandleAsync(ctx);
            return;
        }
        var method = ctx.Request.Method;
        var path = ctx.Request.Path.Value ?? "/";
        var query = ctx.Request.QueryString.Value ?? "";
        var moved = Renamed(path);
        if (moved is not null)
        {
            ctx.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            ctx.Response.Headers.Location = $"https://{Host}{moved}{query}";
            Record(method, path, ctx, StatusCodes.Status301MovedPermanently, 0);
            return;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var repoKey = segments.Length >= 2 ? segments[0] + "/" + segments[1] : "";
        var isPack = segments.Length == 3 && segments[2] is "git-upload-pack" or "git-receive-pack";
        var isDiscovery = segments.Length == 4 && segments[2] == "info" && segments[3] == "refs";
        if (!isPack && !isDiscovery)
        {
            await AnswerAsync(ctx, StatusCodes.Status404NotFound, "text/plain", "not found"u8.ToArray(), method, path);
            return;
        }

        var authorization = ctx.Request.Headers.Authorization.ToString();
        if (!_public.Contains(repoKey) && authorization != ExpectedAuthorization)
        {
            lock (_gate) _unauthorized++;
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            ctx.Response.Headers.WWWAuthenticate = $"Basic realm=\"{Host}\"";
            await AnswerAsync(ctx, StatusCodes.Status401Unauthorized, "application/json", """{"message":"Bad credentials"}"""u8.ToArray(),
                method, path, authorization);
            return;
        }

        var chunkedRequest = ctx.Request.ContentLength is null && method == HttpMethods.Post;
        var gitProtocol = ctx.Request.Headers["Git-Protocol"].ToString();
        var contentEncoding = ctx.Request.Headers.ContentEncoding.ToString();
        var cgi = await RunBackendAsync(ctx, path, query, gitProtocol, contentEncoding);
        if (cgi is null) // the request went away mid-exchange
            return;

        var (status, head, body) = cgi.Value;
        lock (_gate)
        {
            if (chunkedRequest) _chunked++;
            if (isPack && body.LongLength > _largestPack) _largestPack = body.LongLength;
        }

        var cut = _cut is { } armed ? armed : (GitResponseCut?)null;
        _cut = null;
        if (cut is null || body.Length == 0)
        {
            ctx.Response.StatusCode = status;
            foreach (var (name, value) in head) ctx.Response.Headers[name] = value;
            await AnswerAsync(ctx, status, null, body, method, path, authorization, gitProtocol, contentEncoding, chunkedRequest);
            return;
        }

        if (cut == GitResponseCut.Headless)
        {
            // No byte of the answer is written: the reset is the whole response, as when the abort wins the race ahead of
            // the head. The broker must answer its fixed 502; the row pins that outcome fail-closed.
            Record(method, path, ctx, status, 0, authorization, gitProtocol, contentEncoding, chunked: chunkedRequest);
            ctx.Abort();
            return;
        }

        var part = body[..(body.Length / 2)];
        ctx.Response.StatusCode = status;
        foreach (var (name, value) in head) ctx.Response.Headers[name] = value;
        if (cut == GitResponseCut.Chunked) ctx.Response.Headers.TransferEncoding = "chunked";
        else ctx.Response.ContentLength = body.LongLength;
        await ctx.Response.Body.WriteAsync(part, ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        Record(method, path, ctx, status, part.LongLength, authorization, gitProtocol, contentEncoding, chunked: chunkedRequest);
        // The end is never written: neither the remaining declared bytes nor the terminating chunk. The abort is the
        // truncation; the row accepts every genuine abrupt failure (a short declared body, a chunked stream with no end, or
        // the broker's fixed 502 when the reset reaches it first) and rejects only a clean completion.
        ctx.Abort();
    }

    private string? Renamed(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return null;
        return _renames.TryGetValue(segments[0] + "/" + segments[1], out var to)
            ? "/" + segments[0] + "/" + to + (segments.Length > 2 ? "/" + string.Join('/', segments.Skip(2)) : "")
            : null;
    }

    private async Task<(int Status, List<KeyValuePair<string, string>> Head, byte[] Body)?> RunBackendAsync(
        HttpContext ctx, string path, string query, string gitProtocol, string contentEncoding)
    {
        try
        {
            var start = new ProcessStartInfo(_wrapper)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = _repos,
            };
            start.Environment["GIT_BACKEND_REAL"] = _backend;
            start.Environment["CGI_RECORD"] = _record;
            start.Environment["GIT_PROJECT_ROOT"] = _repos;
            start.Environment["GIT_HTTP_EXPORT_ALL"] = "1";
            start.Environment["PATH_INFO"] = path;
            start.Environment["QUERY_STRING"] = query.TrimStart('?');
            start.Environment["REQUEST_METHOD"] = ctx.Request.Method;
            start.Environment["REMOTE_USER"] = _account;
            start.Environment["REMOTE_ADDR"] = IPAddress.Loopback.ToString();
            if (ctx.Request.ContentType is { Length: > 0 } contentType) start.Environment["CONTENT_TYPE"] = contentType;
            if (ctx.Request.ContentLength is { } length) start.Environment["CONTENT_LENGTH"] = length.ToString(CultureInfo.InvariantCulture);
            // What the CGI received, not merely what the client header carried: the bridge passes the coding and the protocol through.
            if (contentEncoding.Length > 0) start.Environment["HTTP_CONTENT_ENCODING"] = contentEncoding;
            if (gitProtocol.Length > 0) start.Environment["GIT_PROTOCOL"] = gitProtocol;

            using var process = Process.Start(start) ?? throw new InvalidOperationException("git http-backend did not start");
            var stdout = ReadAllAsync(process.StandardOutput, MaxCgiBytes, ctx.RequestAborted);
            var stderr = ReadAllAsync(process.StandardError, 1024 * 1024, ctx.RequestAborted);
            await using (process.StandardInput)
                await ctx.Request.Body.CopyToAsync(process.StandardInput.BaseStream, ctx.RequestAborted);

            var body = await stdout;
            var err = await stderr;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"git http-backend exited {process.ExitCode.ToString(CultureInfo.InvariantCulture)}: {err}");

            // CGI output: headers to a blank line, an optional Status header, then the body.
            var at = body.IndexOf("\r\n\r\n"u8);
            if (at < 0) throw new InvalidOperationException("git http-backend answered with no header break");
            var status = StatusCodes.Status200OK;
            var head = new List<KeyValuePair<string, string>>();
            foreach (var line in Encoding.ASCII.GetString(body[..at]).Split("\r\n"))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (name.Equals("Status", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(value.Split(' ')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                    status = parsed;
                else
                    head.Add(new(name, value));
            }
            return (status, head, body[(at + 4)..].ToArray());
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException)
        {
            // The request went away mid-exchange (a truncation row aborts its own read) or the backend could not run: the
            // connection ends unanswered rather than as a fabricated answer.
            return null;
        }
    }

    private async Task AnswerAsync(HttpContext ctx, int status, string? contentType, byte[] body, string method, string path,
        string? authorization = null, string? gitProtocol = null, string? contentEncoding = null, bool chunked = false)
    {
        if (contentType is not null) ctx.Response.ContentType = contentType;
        if (ctx.Response.ContentLength is null && !ctx.Response.Headers.ContainsKey("Transfer-Encoding"))
            ctx.Response.ContentLength = body.LongLength;
        await ctx.Response.Body.WriteAsync(body, ctx.RequestAborted);
        Record(method, path, ctx, status, body.LongLength, authorization, gitProtocol, contentEncoding, chunked: chunked);
    }

    private void Record(string method, string path, HttpContext ctx, int status, long responseBytes,
        string? authorization = null, string? gitProtocol = null, string? contentEncoding = null, string? cookie = null,
        bool chunked = false)
    {
        string? Head(string? given, string value) => given is { Length: > 0 } ? given : value.Length > 0 ? value : null;
        var seen = new Seen(method, path + (ctx.Request.QueryString.Value ?? ""),
            Head(authorization, ctx.Request.Headers.Authorization.ToString()),
            Head(gitProtocol, ctx.Request.Headers["Git-Protocol"].ToString()),
            Head(contentEncoding, ctx.Request.Headers.ContentEncoding.ToString()),
            Head(cookie, ctx.Request.Headers.Cookie.ToString()),
            chunked, status, responseBytes);
        lock (_gate) _seen.Add(seen);
    }

    private static async Task<byte[]> ReadAllAsync(StreamReader reader, int max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[65536];
        int n;
        while ((n = await reader.BaseStream.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, n);
            if (buffer.Length > max) throw new InvalidOperationException("the CGI answer outgrew the fixture's buffer");
        }
        return buffer.ToArray();
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException(file + " did not start");
        using var timed = new CancellationTokenSource(timeout);
        var stdout = process.StandardOutput.ReadToEndAsync(timed.Token);
        var stderr = process.StandardError.ReadToEndAsync(timed.Token);
        await process.WaitForExitAsync(timed.Token);
        return (process.ExitCode, await stdout, await stderr);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
