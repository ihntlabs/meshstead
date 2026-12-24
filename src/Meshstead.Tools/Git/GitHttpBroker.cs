using System.Collections.Concurrent;
using System.Net.Sockets;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;

namespace Meshstead.Tools.Git;

/// <summary>
/// The streaming Git broker: one admitted workspace connection carries exactly one checked, signed request - a smart-HTTP one for the
/// provider's Git host, or one for the provider's API host the connection was admitted for. The gate has already answered the transport-level <c>OK</c> (the sandbox holds the request head until it arrives, so validating first
/// would deadlock); that <c>OK</c> means admitted, not validated, signed, or reached. The broker reads the bounded head, classifies
/// it (<see cref="GitSmartRequest"/>, or <see cref="ApiRequest"/> for an API host), rechecks the cuts and windows with
/// <see cref="EgressConnection.Open"/>, and only then signs:
/// the final revocation check and the header are one atomic <see cref="EgressConnection.Sign"/> under the window gate, immediately
/// before the single send - never a check-then-act, never an unsigned fallback. For <c>Expect: 100-continue</c> the order is
/// validate, Open, sign, one local <c>100 Continue</c>, <c>SendAsync</c>, so the upstream stack never waits for a body the
/// workspace is still holding. The upstream client is rebuilt per request with an infinite timeout; a packfile is never buffered
/// whole. Bytes count through <see cref="EgressConnection.Moved"/> and the idle limit restarts on every read and write. After the
/// one response the broker shuts its send side, drains a bounded amount, and closes: trailing or pipelined bytes can never become
/// a second signed request. A redirect of an API <c>GET</c> or <c>HEAD</c> is followed here (<see cref="ApiRedirects"/>), each hop a
/// connection of the workspace of its own under the gate: one to a signed host checked, admitted and signed afresh, any other unsigned
/// through the ordinary egress decision and dial. Never throws; owns <c>workspace</c> to the close, as the relay path did.
/// </summary>
public sealed class GitHttpBroker(IGitUpstreamTransport transport, TimeProvider time, EgressDialer? dialer = null, IApiHopTransport? hops = null)
{
    /// <summary>The dialer whose attempt cap a redirect's hop takes from.</summary>
    internal EgressDialer? Dialer => dialer;

    /// <summary>Whether this broker follows an API's redirects: it was made with the gate's dialer and a hop transport, as the host makes it.</summary>
    internal bool FollowsRedirects => dialer is not null && hops is not null;

    internal const string BadRequest = "400 Bad Request";
    internal const string Forbidden = "403 Forbidden";
    internal const string BadGateway = "502 Bad Gateway";

    private readonly ConcurrentDictionary<(Guid ConnectionId, string Repo), (string DefaultBranch, DateTimeOffset CachedAt)> _defaultBranchCache = new();

    /// <summary>The broker's own client factory: every request gets a fresh handler and an infinite timeout, so the upstream
    /// cannot be cut by HttpClient's 100-second default while a large packfile streams; the window and the linked cut and idle
    /// tokens bound the exchange.</summary>
    internal static HttpClient NewClient(HttpMessageHandler handler) =>
        new(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task ServeAsync(Stream workspace, EgressConnection connection, TimeSpan idle, CancellationToken stopping)
    {
        var end = EgressEnd.Closed;
        var responded = false;
        var headRead = false;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(stopping, connection.Cut);
        // The response-header wait is idle-bounded like every other step: every workspace read and
        // write bumps this clock, and when no byte has moved for the idle limit it cancels the
        // upstream send - a slow upload keeps bumping, so it is never a whole-upload deadline.
        using var quiet = new Quiet(idle, time);
        var io = new CountingStream(workspace, connection, idle, time, quiet);
        // One writer for the exchange, built before anything can clear the admission (the drain in the finally reuses it).
        // The listener only routes Git-admitted connections here; the fallback host names nothing and is never written.
        var writer = new GitResponseWriter(connection.Git?.Provider.GitHost ?? "localhost", time, idle);
        // Which rules the connection is held to is a fact of its admission: a revocation since then changes neither.
        var api = connection.AdmittedForApi;
        var refusal = api ? EgressRefusal.ApiRefused : EgressRefusal.GitRefused;
        try
        {
            // The reader owns the head's idle limit and answers an over-long or stalled head with null: while it reads, this
            // stream counts only, so the pre-head outcome is the reader's everywhere, never a race of two idle timers.
            io.ApplyIdle = false;
            var head = await GitRequestHeadReader.ReadAsync(io, idle, time, bound.Token);
            io.ApplyIdle = true;
            headRead = head is not null;
            if (head is null)
            {
                // Malformed, over-long, ended early, or idle before the head: refused before any credential could attach,
                // with the same fixed accounting a disallowed row gets.
                RecordRefusal(connection, refusal);
                await writer.RefuseAsync(io, BadRequest, EgressWire.Says(EgressRefusal.BadRequest), stopping);
                responded = true;
                return;
            }
            if (connection.Git is not { } admitted)
            {
                // Only the listener's admitted Git branch reaches here; a connection without its transport is refused like
                // any disallowed request. An API's was revoked as its head was read: that is the credential's own refusal.
                if (api)
                {
                    RecordRefusal(connection, EgressRefusal.GitUnavailable);
                    await writer.RefuseAsync(io, BadGateway, EgressWire.Says(EgressRefusal.GitUnavailable), stopping);
                    responded = true;
                    return;
                }
                RecordRefusal(connection, refusal);
                await writer.RefuseAsync(io, Forbidden, GitSmartRequest.NotAllowlisted, stopping);
                responded = true;
                return;
            }
            if (Classify(head, io, admitted, connection.AdmittedHost, api) is not { } classified)
            {
                RecordRefusal(connection, refusal);
                await writer.RefuseAsync(io, Forbidden, EgressWire.Says(refusal), stopping);
                responded = true;
                return;
            }
            var signed = classified.Request;
            using (signed)
            {
                UnattendedGitGuard.ReceivePackVerdict? receivePackVerdict = null;
                var guardedAtCheck = connection.IsUnattendedGuarded();
                if (guardedAtCheck)
                {
                    if (UnattendedGitGuard.HasMethodOverrideHeader(head))
                    {
                        RecordRefusal(connection, EgressRefusal.UnattendedGuard);
                        await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.UnattendedGuard), stopping);
                        responded = true;
                        return;
                    }

                    if (api)
                    {
                        if (classified.Operation == GitOperation.ApiWrite
                            && !UnattendedGitGuard.IsAllowedUnattendedApiWrite(head.Method, classified.UpstreamUri))
                        {
                            RecordRefusal(connection, EgressRefusal.UnattendedGuard);
                            await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.UnattendedGuard), stopping);
                            responded = true;
                            return;
                        }

                        if (classified.Operation == GitOperation.GraphQl)
                        {
                            if (classified.ExpectContinue)
                            {
                                await writer.WriteContinueAsync(io, stopping);
                                signed.Headers.ExpectContinue = false;
                                signed.Headers.Remove("Expect");
                            }

                            var (ok, bodyBytes, _) = await UnattendedGitGuard.ReadBoundedBodyAsync(head, io, UnattendedGitGuard.MaxGraphQlBodyBytes, stopping);
                            var contentEnc = head.Headers.FirstOrDefault(h => string.Equals(h.Key, "Content-Encoding", StringComparison.OrdinalIgnoreCase)).Value;
                            if (!ok || !UnattendedGitGuard.IsReadOnlyGraphQlRequest(bodyBytes, contentEnc, classified.UpstreamUri))
                            {
                                RecordRefusal(connection, EgressRefusal.UnattendedGuard);
                                await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.UnattendedGuard), stopping);
                                responded = true;
                                return;
                            }

                            var oldContentType = signed.Content?.Headers.ContentType;
                            signed.Content = new ByteArrayContent(bodyBytes);
                            if (oldContentType is not null)
                                signed.Content.Headers.ContentType = oldContentType;
                        }
                    }
                    else if (classified.Operation == GitOperation.Push && string.Equals(head.Method, "POST", StringComparison.OrdinalIgnoreCase))
                    {
                        if (classified.ExpectContinue)
                        {
                            await writer.WriteContinueAsync(io, stopping);
                            signed.Headers.ExpectContinue = false;
                            signed.Headers.Remove("Expect");
                        }

                        receivePackVerdict = await UnattendedGitGuard.InspectReceivePackHeaderAsync(head, io, stopping);
                        if (!receivePackVerdict.Allowed)
                        {
                            RecordRefusal(connection, EgressRefusal.UnattendedGuard);
                            await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.UnattendedGuard), stopping);
                            responded = true;
                            return;
                        }

                        var oldHeaders = signed.Content?.Headers;
                        var hasCl = head.Headers.Any(h => string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase));
                        HttpContent replayed = hasCl
                            ? GitRequestContent.ForLength(receivePackVerdict.BufferedRawBytes, io, oldHeaders?.ContentLength ?? receivePackVerdict.BufferedRawBytes.Length)
                            : GitRequestContent.ForChunked(receivePackVerdict.BufferedRawBytes, io);
                        if (oldHeaders?.ContentType is { } ctHeader)
                            replayed.Headers.ContentType = ctHeader;
                        if (oldHeaders is not null)
                            foreach (var enc in oldHeaders.ContentEncoding)
                                replayed.Headers.ContentEncoding.Add(enc);
                        signed.Content = replayed;
                    }
                }

                var opened = connection.Open();
                if (opened.Refused is { } why)
                {
                    // The OK already went: a cut that landed while the head travelled is a fixed 502 with the cut's own
                    // sentence, not a wire refusal the sandbox can no longer read.
                    await writer.RefuseAsync(io, BadGateway, EgressWire.Says(why, opened.Figure), stopping);
                    responded = true;
                    end = connection.End ?? EgressEnd.Closed;
                    return;
                }
                if (!guardedAtCheck && connection.IsUnattendedGuarded())
                {
                    RecordRefusal(connection, EgressRefusal.UnattendedGuard);
                    await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.UnattendedGuard), stopping);
                    responded = true;
                    return;
                }
                if (receivePackVerdict is { TargetBranches.Count: > 0 })
                {
                    var defaultBranch = await ResolveDefaultBranchAsync(admitted, connection, classified.Repository, stopping);
                    if (string.IsNullOrWhiteSpace(defaultBranch)
                        || receivePackVerdict.TargetBranches.Any(b => UnattendedGitGuard.IsProtectedBranchName(b, defaultBranch)))
                    {
                        RecordRefusal(connection, EgressRefusal.UnattendedGuard);
                        await writer.RefuseAsync(io, Forbidden, EgressWire.Says(EgressRefusal.UnattendedGuard), stopping);
                        responded = true;
                        return;
                    }
                }
                if (admitted.Lease?.EphemeralSource is { } ephemeralSource)
                {
                    var refreshResult = await ephemeralSource.ResolveAsync(bound.Token);
                    if (!refreshResult.Succeeded || refreshResult.Secret is null)
                    {
                        RecordRefusal(connection, EgressRefusal.SecretRefreshFailed);
                        await SecretHttpBroker.WriteUtf8RefusalAsync(io, BadGateway, EgressWire.Says(EgressRefusal.SecretRefreshFailed), stopping);
                        responded = true;
                        end = connection.End ?? EgressEnd.Closed;
                        return;
                    }
                    admitted.Lease.UpdateSecret(refreshResult.Secret.Value);
                }
                io.GoLive();
                using var client = NewClient(transport.Create());
                if (!connection.Sign(signed))
                {
                    // Revoked or cut at the pre-sign seam: no header was attached and nothing is sent upstream.
                    await writer.RefuseAsync(io, BadGateway, EgressWire.Says(EgressRefusal.GitUnavailable), stopping);
                    responded = true;
                    end = connection.End ?? EgressEnd.Closed;
                    return;
                }
                // Signed, immediately before the one send: the gate re-checks under its lock that every open window still
                // leases a live credential, and every one of them records the attempt. An attempt is all this is - never
                // that Git accepted a ref or a push completed.
                connection.GitUsed(classified.Repository, classified.Operation);
                if (classified.ExpectContinue && !(guardedAtCheck && (classified.Operation == GitOperation.Push || classified.Operation == GitOperation.GraphQl)))
                    await writer.WriteContinueAsync(io, stopping);
                HttpResponseMessage response;
                try
                {
                    using var headerWait = CancellationTokenSource.CreateLinkedTokenSource(bound.Token, quiet.Token);
                    response = await client.SendAsync(signed, HttpCompletionOption.ResponseHeadersRead, headerWait.Token);
                }
                catch (Exception e) when (e is HttpRequestException or IOException or SocketException or OperationCanceledException
                                              or ObjectDisposedException)
                {
                    if (bound.IsCancellationRequested)
                    {
                        end = EndOf(connection, refusal, stopping, io, headRead, responded);
                        return;
                    }
                    if (quiet.Lapsed)
                    {
                        // The provider took the request and then stayed silent past the idle limit:
                        // the exchange ends unanswered, exactly like an idle cut.
                        end = EgressEnd.Idle;
                        return;
                    }
                    await writer.RefuseAsync(io, BadGateway, GitResponseWriter.UpstreamFailed, stopping);
                    responded = true;
                    return;
                }
                if (!api || !FollowsRedirects)
                {
                    using (response) end = api
                        ? await writer.WriteAsync(response, classified.UpstreamUri, io, signed.Method, classified.RewriteLocationTo, bound.Token)
                        : await writer.WriteAsync(response, classified.UpstreamUri, io, bound.Token);
                    responded = true;
                    return;
                }
                var followed = await FollowAsync(head, admitted, connection, new Answer(response, classified.UpstreamUri), quiet, bound.Token, stopping);
                if (followed is null)
                {
                    await writer.RefuseAsync(io, BadGateway, ApiRedirects.Refused, stopping);
                    responded = true;
                    return;
                }
                using (followed)
                {
                    using var cut = CancellationTokenSource.CreateLinkedTokenSource(bound.Token, followed.Cut);
                    end = await writer.WriteAsync(followed.Response, followed.Uri, io, signed.Method, classified.RewriteLocationTo, cut.Token);
                    responded = true;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // A redirect's host that stayed silent past the idle limit ends the exchange as the provider's own silence does.
            end = EndOf(connection, refusal, stopping, io, headRead, responded);
            if (api && end == EgressEnd.Closed && quiet.Lapsed && !stopping.IsCancellationRequested) end = EgressEnd.Idle;
        }
        finally
        {
            if (responded)
            {
                try
                {
                    await writer.DrainAsync(io, bound.Token);
                }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    // The drain is a courtesy; whatever it hit, the close below stands.
                }
            }
            connection.Ended(end);
            io.Dispose();
        }
    }

    /// <summary>One checked request, whichever rules checked it: what the rest of the exchange needs of it. A class and not a record: a
    /// record would print its members, and a signed request prints its credential.</summary>
    internal sealed class Classified(HttpRequestMessage request, Uri upstreamUri, string? repository, GitOperation operation, bool expectContinue,
        Func<Uri, bool>? rewriteLocationTo)
    {
        public HttpRequestMessage Request => request;
        public Uri UpstreamUri => upstreamUri;
        public string? Repository => repository;
        public GitOperation Operation => operation;
        public bool ExpectContinue => expectContinue;
        public Func<Uri, bool>? RewriteLocationTo => rewriteLocationTo;
    }

    /// <summary>The head by the rules of the host the connection was admitted for, or null: Git's for the provider's Git host, the API's for
    /// an API host. An API's <c>Location</c> is rewritten for the hosts this connection signs, and only for a request that came through the
    /// proxy: one that came down the socket is followed down the socket.</summary>
    private static Classified? Classify(GitRequestHead head, Stream body, GitTransportOption admitted, string? host, bool api)
    {
        if (!api)
            return GitSmartRequest.TryCreate(head, body, admitted.Provider, out var git, out var gitRequest, out _)
                ? new(gitRequest!, git!.UpstreamUri, git.Repository, git.Operation, git.ExpectContinue, null)
                : null;
        if (host is null || !ApiRequest.TryCreate(head, body, host, out var target, out var request)) return null;
        var signed = admitted.SignedHosts;
        return new(request!, target!.UpstreamUri, target.Repository, target.Operation, target.ExpectContinue,
            target.OriginForm ? null : uri => signed.Contains(uri.Host, StringComparer.Ordinal));
    }

    /// <summary>An answer and what it answers; of a hop, its own connection, client and request too. Disposing it ends them all. A class, as
    /// <see cref="Classified"/> is.</summary>
    internal sealed class Answer(HttpResponseMessage response, Uri uri, EgressConnection? hop = null, HttpClient? client = null,
        HttpRequestMessage? request = null, CancellationTokenSource? abandoned = null) : IDisposable
    {
        public HttpResponseMessage Response => response;
        public Uri Uri => uri;

        /// <summary>Fires when the hop's own connection is cut.</summary>
        public CancellationToken Cut => hop?.Cut ?? CancellationToken.None;

        public void Dispose()
        {
            response.Dispose();
            request?.Dispose();
            client?.Dispose();
            abandoned?.Dispose();
            hop?.Ended(EgressEnd.Closed);
            hop?.Dispose();
        }
    }

    /// <summary>
    /// Follows <paramref name="answer"/>'s redirects, at most <see cref="ApiRedirects.Max"/>: the first answer that is not one to follow, or
    /// null when a hop may not be made or failed, or one redirect too many came. Every answer but the one returned is disposed. A cut, a
    /// host stop or the idle limit throws the cancellation, as a first send's does. Once a hop has left the signed hosts the chain is never
    /// signed again: a host that is not the provider's cannot choose a request the credential is sent with.
    /// </summary>
    private async Task<Answer?> FollowAsync(GitRequestHead head, GitTransportOption admitted, EgressConnection connection, Answer answer,
        Quiet quiet, CancellationToken bound, CancellationToken stopping)
    {
        var method = new HttpMethod(head.Method);
        var left = false;
        for (var followed = 0; ; followed++)
        {
            if (ApiRedirects.Next(method, answer.Response, answer.Uri) is not { } next) return answer;
            answer.Dispose();
            if (followed == ApiRedirects.Max || ApiRedirects.HopHost(next) is not { } host) return null;
            var signed = admitted.SignedHosts.Contains(host, StringComparer.Ordinal);
            if (signed && left) return null;
            left |= !signed;
            if (await HopAsync(method, head, host, signed, connection, next, quiet, bound, stopping) is not { } hop) return null;
            answer = hop;
        }
    }

    /// <summary>One hop to <paramref name="next"/> at <paramref name="host"/>: its answer, or null when it may not be made or failed.</summary>
    private async Task<Answer?> HopAsync(HttpMethod method, GitRequestHead head, string host, bool signed, EgressConnection connection, Uri next,
        Quiet quiet, CancellationToken bound, CancellationToken stopping)
    {
        // Cut between the answer and here: nothing more is registered, admitted or recorded for it.
        bound.ThrowIfCancellationRequested();
        ApiTarget? target = null;
        HttpRequestMessage? request;
        if (!signed) request = ApiRedirects.Unsigned(method, next, head);
        else if (!ApiRequest.TryCreate(ApiRedirects.Signed(head, host, next.PathAndQuery), Stream.Null, host, out target, out request)) return null;

        var hop = connection.RegisterHop();
        // A hop given up on takes its dial with it: a pending connect may outlive the request it was made for.
        var abandoned = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        HttpClient? client = null;
        HttpResponseMessage? response = null;
        try
        {
            // The ordinary decision for a host that is not signed; the window intersection, once more, for one that is.
            if (hop.Admit(target is null ? EgressKind.Connect : EgressKind.Http, host, EgressDecision.HttpsPort, overRate: !dialer!.TryTake(hop.Key),
                    dialer.MaxOpen) is not null) return null;
            client = NewClient(target is null ? hops!.Create(hop, abandoned.Token) : transport.Create());
            if (target is not null)
            {
                if (hop.Open().Refused is not null || !hop.Sign(request!)) return null;
                hop.GitUsed(target.Repository, target.Operation);
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(bound, hop.Cut, quiet.Token);
            response = await client.SendAsync(request!, HttpCompletionOption.ResponseHeadersRead, wait.Token);
            return new Answer(response, target?.UpstreamUri ?? next, hop, client, request, abandoned);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The whole exchange's end is the caller's; a hop's own failure is the fixed 502.
            bound.ThrowIfCancellationRequested();
            quiet.Token.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            if (response is null)
            {
                abandoned.Cancel();
                request!.Dispose();
                client?.Dispose();
                // It is linked to the host's own stop, which would hold it for as long as the core runs.
                abandoned.Dispose();
                // A hop let through and never dialled still leaves its row.
                RecordRefusal(hop, EgressAnswer.No(EgressRefusal.Unreachable, dialer!.ConnectSeconds));
                hop.Dispose();
            }
        }
    }

    /// <summary>How an exchange that failed on the wire ends: the cut's own reason when the connection was cut (recording the
    /// refusal first, so a dialling cut is never lost from the window's record), nothing more on a host stop, and the idle limit
    /// when the stall, not the peer, ended it.</summary>
    internal static EgressEnd EndOf(EgressConnection connection, EgressRefusal refusal, CancellationToken stopping, CountingStream io, bool headRead, bool responded)
    {
        if (connection.Cut.IsCancellationRequested)
        {
            RecordRefusal(connection, refusal);
            return connection.End ?? EgressEnd.Closed;
        }
        if (stopping.IsCancellationRequested) return EgressEnd.Closed;
        if (io.IdleLapsed)
        {
            // An idle limit before the head read out is refused like any unreadable head: the row exists either way.
            if (!headRead && !responded) RecordRefusal(connection, refusal);
            return EgressEnd.Idle;
        }
        return EgressEnd.Closed;
    }

    /// <summary>Records the fixed refusal; the verdict the cut answers with (its own) wins when the connection was cut meanwhile.</summary>
    internal static void RecordRefusal(EgressConnection connection, EgressRefusal refusal) => RecordRefusal(connection, EgressAnswer.No(refusal));

    internal static void RecordRefusal(EgressConnection connection, EgressAnswer refusal)
    {
        try
        {
            connection.Refuse(refusal);
        }
        catch (InvalidOperationException)
        {
            // Decided already (the exchange reached Open): there is a row, or the connection is gone.
        }
    }

    /// <summary>
    /// The idle clock for the response-header wait: every workspace read and write bumps it; when no byte has
    /// moved for the idle limit it fires. The exposed token is stable for the whole exchange - each bump swaps
    /// the epoch underneath and relays that epoch's cancellation into the one token callers link against.
    /// </summary>
    private async Task<string?> ResolveDefaultBranchAsync(
        GitTransportOption admitted,
        EgressConnection connection,
        string? repository,
        CancellationToken ct)
    {
        if (admitted.ConnectionId is not { } connId || string.IsNullOrWhiteSpace(repository))
            return null;

        var key = (connId, repository);
        var now = DateTimeOffset.UtcNow;
        if (_defaultBranchCache.TryGetValue(key, out var cached) && now - cached.CachedAt < TimeSpan.FromMinutes(10))
            return cached.DefaultBranch;

        if (_defaultBranchCache.Count > 500)
            _defaultBranchCache.Clear();

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var uri = new Uri($"https://{admitted.Provider.GitHost}/{repository}.git/info/refs?service=git-upload-pack");
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!connection.Sign(req))
                return null;
            using var client = NewClient(transport.Create());
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode)
                return null;
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            var buf = new byte[16_384];
            var total = 0;
            while (total < buf.Length)
            {
                var read = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), cts.Token);
                if (read == 0) break;
                total += read;
            }
            var body = System.Text.Encoding.UTF8.GetString(buf, 0, total);
            if (UnattendedGitGuard.TryParseDefaultBranchFromInfoRefs(body, out var branch) && !string.IsNullOrWhiteSpace(branch))
            {
                _defaultBranchCache[key] = (branch, now);
                return branch;
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal sealed class Quiet : IDisposable
    {
        private readonly object _gate = new();
        private readonly TimeSpan _idle;
        private readonly TimeProvider _time;
        private readonly CancellationTokenSource _fired = new();
        private CancellationTokenSource _epoch;

        public Quiet(TimeSpan idle, TimeProvider time)
        {
            _idle = idle;
            _time = time;
            _epoch = new CancellationTokenSource(idle, time);
            _epoch.Token.Register(static state => ((CancellationTokenSource)state!).Cancel(), _fired);
        }

        public CancellationToken Token => _fired.Token;

        /// <summary>True when the current quiet spell outlasted the idle limit.</summary>
        public bool Lapsed => _fired.IsCancellationRequested;

        public void Bump()
        {
            CancellationTokenSource old;
            lock (_gate)
            {
                old = _epoch;
                _epoch = new CancellationTokenSource(_idle, _time);
                _epoch.Token.Register(static state => ((CancellationTokenSource)state!).Cancel(), _fired);
            }
            old.Dispose();
        }

        public void Dispose()
        {
            lock (_gate) _epoch.Dispose();
            _fired.Dispose();
        }
    }

    /// <summary>
    /// The workspace stream with the gate's accounting: every read and write counts into the connection's windows (through
    /// <see cref="EgressConnection.Moved"/>, so a refused connection's bytes never land on a record) and restarts the idle limit.
    /// The caller's token is the only cancellation: streaming operations pass the cut-linked token, fixed responses pass the
    /// host-stop token alone, so a cut connection still receives its fixed sentence. Bytes that move before the connection opens
    /// are buffered and flushed at <see cref="GoLive"/>, since <see cref="EgressConnection.Moved"/> counts only an open connection.
    /// Every operation also bumps the broker's <see cref="Quiet"/> clock, so a live upload keeps the response-header wait alive.
    /// </summary>
    internal sealed class CountingStream(Stream inner, EgressConnection connection, TimeSpan idle, TimeProvider time,
        Quiet? quiet) : Stream
    {
        private long _up, _down;
        private bool _live;

        /// <summary>False while the head reader owns the idle limit: then this stream counts without adding a second timer.</summary>
        public bool ApplyIdle { get; set; } = true;

        /// <summary>True when the last operation ended on the idle limit rather than the peer.</summary>
        public bool IdleLapsed { get; private set; }

        public void GoLive()
        {
            var (up, down) = (_up, _down);
            _live = true;
            if (up > 0 || down > 0) connection.Moved(up, down);
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!ApplyIdle) return await ReadCountedAsync(buffer, ct);
            using var idleOut = new CancellationTokenSource(idle, time);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, idleOut.Token);
            int n;
            try
            {
                n = await inner.ReadAsync(buffer, read.Token);
            }
            catch (OperationCanceledException) when (idleOut.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                IdleLapsed = true;
                throw;
            }
            Count(n, 0);
            quiet?.Bump();
            return n;
        }

        private async ValueTask<int> ReadCountedAsync(Memory<byte> buffer, CancellationToken ct)
        {
            var n = await inner.ReadAsync(buffer, ct);
            Count(n, 0);
            quiet?.Bump();
            return n;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            using var idleOut = new CancellationTokenSource(idle, time);
            using var write = CancellationTokenSource.CreateLinkedTokenSource(ct, idleOut.Token);
            try
            {
                await inner.WriteAsync(buffer, write.Token);
            }
            catch (OperationCanceledException) when (idleOut.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                IdleLapsed = true;
                throw;
            }
            Count(0, buffer.Length);
            quiet?.Bump();
        }

        private void Count(int up, int down)
        {
            if (up > 0) _up += up;
            if (down > 0) _down += down;
            if (_live) connection.Moved(up, down);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
