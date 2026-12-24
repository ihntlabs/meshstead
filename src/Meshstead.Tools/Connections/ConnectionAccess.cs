using System.Net;
using System.Net.Http.Headers;
using Marten;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Tools;

namespace Meshstead.Connections;

/// <summary>
/// How a tool reaches a connection (<see cref="IConnectionAccess"/>): only the call's own speaker's, only in their own private chat (a
/// person's own turn, or their own job's run), and only at the origins recorded when it was connected. An origin the org listed as an
/// internal destination is reached at that destination's pinned addresses alone; an origin it did not list is reached only over https,
/// at public addresses. The secret goes on each request inside the client (<see cref="SignedClient"/>), never to the tool. Scoped: it
/// reads the call from the message's <see cref="ToolCallScope"/>.
/// </summary>
public sealed class ConnectionAccess(
    ToolCallScope call,
    ConnectionStore store,
    InternalDestinations destinations,
    IEnumerable<IConnectionKind> kinds,
    IConnectionTransport transport,
    IPluginCatalog? plugins = null,
    IDocumentStore? documentStore = null,
    ConnectionTokenRefresher? refresher = null) : IConnectionAccess
{
    /// <summary>How long one request of a connection may take.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private const string ConnectIt = "Connect it in Settings > Connections.";

    /// <summary>The most bytes of one answer a connection's client reads; a longer answer fails the request.</summary>
    public const int MaxResponseBytes = 5 * 1024 * 1024;

    /// <summary>
    /// The speaker's connection of <paramref name="kind"/>, ready to use, or the sentence that says why not. Fails closed: with no call
    /// in the scope, nothing is reached.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="kind"/> is not a registered connection kind.</exception>
    public async Task<ConnectionUse> ForSpeakerAsync(string kind, CancellationToken ct)
    {
        var k = kinds.FirstOrDefault(x => x.Id == kind) ?? throw new ArgumentException($"There is no connection kind {kind}.", nameof(kind));
        if (call.Context is not { } ctx || !IsOwnPrivateTurn(ctx)) return Refused($"I can only use your {k.DisplayName} in your private chat with me.");

        if (plugins is not null && documentStore is not null && plugins.PluginOfConnectionKind(k.Id) is { } pluginId)
        {
            await using var q = documentStore.QuerySession();
            var org = await q.LoadAsync<Organization>(ctx.Org.Value, ct);
            if (org is not null && !org.IsPluginEnabled(pluginId))
                return Refused($"{k.DisplayName} is disabled for this organization.");
        }

        var connection = await store.FindAsync(ctx.Org, ctx.Speaker, k.Id, ct);
        if (connection is null) return Refused($"You haven't connected {k.DisplayName}. {ConnectIt}");
        var unreadable = $"Your {k.DisplayName} connection can't be read any more. {ConnectIt}";
        string secret;
        if (refresher is not null && (connection.RefreshTokenBlobId is not null || connection.AccessTokenExpiresAt is not null || connection.ReconnectRequired))
        {
            var resolved = await refresher.CreateSource(connection).ResolveAsync(ct);
            if (!resolved.Succeeded || resolved.Secret is not { } refreshed)
                return Refused(resolved.Error ?? $"Your {k.DisplayName} connection expired and could not be refreshed. {ConnectIt}");
            secret = refreshed.Value;
        }
        else if (await store.SecretOfAsync(connection, ct) is { } storedSecret)
        {
            secret = storedSecret;
        }
        else
        {
            return Refused(unreadable);
        }

        var origins = new List<Origin>();
        var listed = new List<ApprovedDestination>();
        foreach (var text in connection.Origins)
        {
            // The origins are bound into the sealed secret, so one that does not read is a record edited since: it did not open above.
            if (!Origin.TryParse(text, out var origin)) return Refused(unreadable);
            // Looked up for every use: an entry an admin removed, or that was never there, lifts nothing.
            if (await destinations.FindAsync(ctx.Org, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } entry) listed.Add(ApprovedDestination.Of(entry));
            else if (!origin.IsHttps) return Refused(MayNotReach(origin.Host, origin.Port, k));
            origins.Add(origin);
        }

        return new ConnectionUse
        {
            Http = SignedClient(k, secret, origins, listed, transport),
            ConnectionId = connection.Id,
            Origin = k.Hosts.Count == 0 ? origins[0].ToString() : null,
            Account = connection.Account,
        };
    }

    /// <summary>
    /// The sentence for an origin Meshstead may not reach now, which connecting again can mend: its entry was removed, or its address is
    /// not the one allowed. Also the message of the <see cref="ConnectionNotAllowedException"/> a request raises when the connector
    /// refuses it for that reason.
    /// </summary>
    public static string MayNotReach(string host, int port, IConnectionKind kind) =>
        $"Meshstead may not reach {HostPort(host, port)} now: its address changed or an admin removed it. Connect {kind.DisplayName} again.";

    /// <summary>
    /// The sentence for an origin at an address this server never reaches, which connecting again cannot mend (and a reconnect can cost a
    /// token the service shows only once): this server's own machine, loopback, its own networks, or a private address for a service
    /// on the internet.
    /// </summary>
    public static string NeverReaches(string host, int port, IConnectionKind kind) =>
        $"{HostPort(host, port)} is not an address Meshstead may reach from this server. Connecting {kind.DisplayName} again won't help.";

    private static string HostPort(string host, int port) => $"{(host.Contains(':') ? $"[{host}]" : host)}:{port}";

    /// <summary>
    /// A client that sends <paramref name="secret"/> with each request, and only to one of <paramref name="origins"/> (see
    /// <see cref="SigningHandler"/>), through a new handler of <paramref name="transport"/> for <paramref name="destinations"/>: the
    /// internal destinations among the origins, with their pinned addresses. For a kind that asks for an address, its
    /// <c>BaseAddress</c> is the one origin. At most <see cref="Timeout"/> a request and <see cref="MaxResponseBytes"/> an answer,
    /// however the answer is read (buffered, as a string or as a stream; after decompression), over HTTP/1.1 only. Also what the secret
    /// card checks a candidate with, before anything is stored.
    /// </summary>
    public static HttpClient SignedClient(IConnectionKind kind, string secret, IReadOnlyList<Origin> origins, IReadOnlyList<ApprovedDestination> destinations,
        IConnectionTransport transport)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        ArgumentNullException.ThrowIfNull(transport);
        if (origins.Count == 0) throw new ArgumentException("A connection has at least one origin.", nameof(origins));
        var signing = new SigningHandler(secret, origins, destinations, kind) { InnerHandler = transport.Create(destinations) };
        return new HttpClient(signing, disposeHandler: true)
        {
            Timeout = Timeout,
            MaxResponseContentBufferSize = MaxResponseBytes,
            BaseAddress = kind.Hosts.Count == 0 ? new Uri(origins[0].ToString()) : null,
        };
    }

    private static ConnectionUse Refused(string sentence) => new() { Refusal = sentence };

    // The speaker is the turn's whole audience, and the turn is the speaker's own message, or a job's (a job's turn is built only in its
    // owner's private room, with the owner as its whole audience). An agent's turn, or a turn with more than one initiator, is not.
    public static bool IsOwnPrivateTurn(TurnContext ctx) =>
        ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker)
        && ctx.InitiatedBy is [var only] && (only == Initiators.Person(ctx.Speaker) || only.Kind == InitiatorKind.Job);
}

/// <summary>
/// The one place a connection's secret is put on a request. A request goes on only when its scheme, host (normalised) and port are one
/// of the connection's recorded origins, it names no user, and it carries no <c>Authorization</c>, <c>Host</c> or
/// <c>Proxy-Authorization</c> of its own; a plain http origin goes on only when it is an internal destination. Anything else is
/// refused (<see cref="ConnectionRefusedException"/>) before the secret is attached. The headers are checked by name, so a value set
/// without validation that does not parse is refused too. The secret is then attached as a bearer token and taken off the request
/// again when the send ends, however it ends. A connector's refusal from below is a <see cref="ConnectionNotAllowedException"/> (with
/// the sentence that says whether connecting again helps), a cancelled send stays a cancellation, and any other failure (a name with no
/// address among them) is a <see cref="ConnectionFailedException"/> that names the host and the failure's type, with no inner
/// exception, so nothing of the request leaves in an error. The answer is read to <see cref="ConnectionAccess.MaxResponseBytes"/> at
/// most, however the tool reads it (<see cref="CappedContent"/>).
/// </summary>
internal sealed class SigningHandler(string secret, IReadOnlyList<Origin> origins, IReadOnlyList<ApprovedDestination> destinations, IConnectionKind kind)
    : DelegatingHandler
{
    private string? _secret = secret;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var secret = _secret ?? throw new ObjectDisposedException(nameof(SigningHandler));
        var uri = request.RequestUri;
        var host = uri is { IsAbsoluteUri: true } ? GuardedConnector.NormaliseHost(uri.IdnHost) : null;
        if (uri is null || host is null || uri.UserInfo.Length > 0 || !origins.Any(o => o.Scheme == uri.Scheme && o.Host == host && o.Port == uri.Port))
            throw new ConnectionRefusedException($"{uri?.Host ?? "That address"} is not one of this connection's addresses.");
        var listed = destinations.Any(d => d.Host == host && d.Port == uri.Port);
        if (uri.Scheme != Uri.UriSchemeHttps && !listed)
            throw new ConnectionRefusedException($"{uri.Host} may only be reached over https.");
        // By name, whatever the value: a typed property reads as null for a value added without validation that does not parse.
        var own = request.Headers.NonValidated;
        if (own.Contains("Authorization") || own.Contains("Host") || own.Contains("Proxy-Authorization"))
            throw new ConnectionRefusedException("A connection's request may not carry its own Authorization, Host or Proxy-Authorization header.");

        // HTTP/1.1 exactly, whatever the request asked for: one connection never carries two requests, so each is checked when it opens.
        request.Version = HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        HttpResponseMessage response;
        try
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            response = await base.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller's cancellation, or the client's timeout (which the client words itself): theirs to answer, not a failure here.
            throw;
        }
        catch (Exception e) when (ConnectorRefusal(e) is { Reason: not FetchRefusal.NoAddress } refusal)
        {
            // Connecting again mends a pin that no longer matches, or an address kind's origin whose entry was removed; it never mends
            // the floor, or a catalog host that answers a private address.
            var mends = !refusal.Floor && refusal.Reason == FetchRefusal.Local && kind.Hosts.Count == 0;
            throw new ConnectionNotAllowedException(mends ? ConnectionAccess.MayNotReach(host, uri.Port, kind) : ConnectionAccess.NeverReaches(host, uri.Port, kind));
        }
        catch (Exception e)
        {
            throw new ConnectionFailedException($"The request to {uri.Host} failed ({e.GetType().Name}).");
        }
        finally
        {
            request.Headers.Authorization = null;
        }

        if (response.Content.Headers.ContentLength > ConnectionAccess.MaxResponseBytes)
        {
            response.Dispose();
            throw CappedContent.Over(uri.Host);
        }
        response.Content = new CappedContent(response.Content, uri.Host);
        return response;
    }

    private static FetchRefusedException? ConnectorRefusal(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException)
            if (x is FetchRefusedException refused) return refused;
        return null;
    }

    protected override void Dispose(bool disposing)
    {
        _secret = null;
        base.Dispose(disposing);
    }
}

/// <summary>
/// An answer's content, read to <see cref="ConnectionAccess.MaxResponseBytes"/> at most however it is read: buffered by the client, as a
/// string, or as a stream after <c>ResponseHeadersRead</c> or <c>GetStreamAsync</c>, which the client's own buffer size does not
/// reach. It counts the bytes the handler hands up, so a compressed answer is counted as it expands. A longer answer fails the read
/// with a <see cref="ConnectionFailedException"/>.
/// </summary>
internal sealed class CappedContent : HttpContent
{
    private readonly HttpContent _inner;
    private readonly string _host;

    public CappedContent(HttpContent inner, string host)
    {
        _inner = inner;
        _host = host;
        foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    public static ConnectionFailedException Over(string host) =>
        new($"The request to {host} failed (its answer is over {ConnectionAccess.MaxResponseBytes / (1024 * 1024)} MB).");

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        await using var source = await CreateContentReadStreamAsync(cancellationToken);
        await source.CopyToAsync(stream, cancellationToken);
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
        new CappedStream(await _inner.ReadAsStreamAsync(cancellationToken), _host);

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    private sealed class CappedStream(Stream inner, string host) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        private int Count(int n)
        {
            _read += n;
            return _read > ConnectionAccess.MaxResponseBytes ? throw Over(host) : n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
