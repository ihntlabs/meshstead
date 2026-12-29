using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools;

/// <summary>
/// The core's side of the sandbox API. Every call carries the bearer token and its own deadline; every failure becomes a
/// <see cref="SandboxUnavailableException"/> with one of three fixed messages, plus the sandbox's own title for a 400 or a 409. A
/// failed restore instead carries the sandbox's own fixed words for what became of the files (its problem's detail).
/// Those two are read only when they are one line, short, and free of the token; nothing else from a response body, and
/// nothing from a transport exception, is copied into an exception. The client logs nothing.
/// </summary>
/// <remarks>
/// The <see cref="HttpClient"/> must have an infinite <see cref="HttpClient.Timeout"/> (the deadlines here are the only
/// ones) and a <see cref="HttpClient.BaseAddress"/> that ends in a slash.
/// </remarks>
public sealed class SandboxClient(HttpClient http, IOptions<SandboxOptions> options, TimeProvider time) : ISandboxClient
{
    public const string CantBeReached = "The sandbox can't be reached.";
    public const string TookTooLong = "The sandbox took too long to answer.";
    public const string Refused = "The sandbox refused the request.";
    /// <summary>A 404 that is not "nothing at that path": the sandbox has no export route.</summary>
    public const string ExportUnsupported = "The sandbox is older than the core: update it to share files.";
    /// <summary>The protocol whose sandbox takes the run request's non-secret Git transport descriptors whole
    /// (<see cref="RunRequest.GitTransports"/>): 6 added them and 7 their signed hosts and commit identity. A sandbox below 6 reads them as
    /// absent, and a private clone would silently downgrade to anonymous Git.</summary>
    public const int GitTransportProtocol = 7;
    /// <summary>A run carrying Git transport descriptors against a sandbox below <see cref="GitTransportProtocol"/>: both move together.</summary>
    public const string GitUnsupported = "The sandbox is older than the core: update both to protocol 7 to use a connected Git provider.";
    /// <summary>The protocol whose sandbox injects <see cref="RunRequest.SecretEnvironment"/> per command.</summary>
    public const int SecretEnvironmentProtocol = 9;
    /// <summary>A run carrying secret environment variables against a sandbox below <see cref="SecretEnvironmentProtocol"/>.</summary>
    public const string SecretEnvironmentUnsupported = "The sandbox needs an update before saved secrets can be injected into commands.";
    /// <summary>The protocol that added the lifecycle routes (usage, stop, delete workspace, delete checkpoints): a sandbox below it has none.</summary>
    public const int LifecycleProtocol = 2;
    /// <summary>The protocol that added <c>GET /v1/workspaces</c> for orphan reconciliation.</summary>
    public const int ListWorkspacesProtocol = 12;
    /// <summary>A 404 from a lifecycle route: the sandbox has none of the routes added in protocol 2.</summary>
    public const string LifecycleUnsupported = "The sandbox is older than the core: update it to download, archive or delete workspaces.";
    /// <summary>
    /// A restore given up on. The sandbox may have queued it behind a snapshot and still finish it after this, so the
    /// words must not say it failed.
    /// </summary>
    public const string RestoreTookTooLong = "This is taking longer than expected and may still finish. Check the files before trying again.";
    /// <summary>A restore the sandbox marked half done, whose own words could not be passed on.</summary>
    public const string RestoreHalfDone = "The restore stopped partway: the workspace's files are half put back.";

    /// <summary>
    /// What a run waits beyond its command's own budget: the sandbox's checkpoint, start-up and answering.
    /// </summary>
    private static readonly TimeSpan RunMargin = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FileOperation = TimeSpan.FromSeconds(40);
    /// <summary>
    /// A write's: above the sandbox's own deadline for one that may make the checkpoint (35 s: the file operation plus the
    /// checkpoint wait), so the sandbox answers first.
    /// </summary>
    public static readonly TimeSpan FileWrite = TimeSpan.FromSeconds(58);
    /// <summary>A restore copies the workspace twice.</summary>
    private static readonly TimeSpan Restore = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan Status = TimeSpan.FromSeconds(20);
    /// <summary>
    /// What an export waits for its headers: the sandbox's own budget for the copy and a margin. The body is not bounded
    /// here: it is read by the caller, who bounds it.
    /// </summary>
    private static readonly TimeSpan ExportHeaders = TimeSpan.FromSeconds(SandboxLimits.ExportSeconds + 5);
    /// <summary>A usage count: the sandbox's 20 s for the count, the wait for the workspace's container, and a margin.</summary>
    private static readonly TimeSpan Usage = TimeSpan.FromSeconds(45);
    /// <summary>A stop or a delete: the container's stop, the volume's removal (30 s) and a margin.</summary>
    private static readonly TimeSpan Lifecycle = TimeSpan.FromSeconds(60);
    /// <summary>
    /// What a zip waits for its headers, which come with the first byte: the usage count, then the sandbox's own budget for
    /// the whole zip and its backstop. The body is not bounded here: it is read by the caller, who bounds it.
    /// </summary>
    private static readonly TimeSpan ZipHeaders = TimeSpan.FromSeconds(SandboxLimits.ZipSeconds + 30);
    /// <summary>
    /// What a manifest waits: the sandbox's own 10 s bound (the walk, waiting for the workspace's machine included) and a
    /// margin for the answer's travel.
    /// </summary>
    private static readonly TimeSpan Manifest = TimeSpan.FromSeconds(15);

    /// <summary>The most of an error body that is read, to look for its title.</summary>
    private const int MaxProblemBytes = 8 * 1024;
    private const int MaxTitleLength = 200;
    /// <summary>A failed restore's detail says what became of the files and what to restore next; it names a checkpoint id.</summary>
    private const int MaxRestoreDetailLength = 400;
    /// <summary>The longest sentence a 503's <c>error</c> passes on: the sandbox's reason for running no backend, which may name an error.</summary>
    private const int MaxErrorLength = 400;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
    {
        // The sandbox refuses a timeout above its maximum; the cap only keeps the deadline a valid timer.
        var command = TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 0, SandboxLimits.MaxTimeoutSeconds));
        // A run carrying Git transports needs a sandbox of protocol 7, which turns the descriptors into the command's fixed
        // Git environment. An older sandbox reads an added JSON field as absent and would run the command with no such
        // environment - a private clone silently downgraded to anonymous Git - so the protocol is asked first, once per
        // descriptor-bearing run, with no cache: a sandbox below 7 is the fixed sentence, and a status that cannot be read
        // is the ordinary unavailable error. No descriptors: the request path is exactly what it always was.
        if (request.GitTransports is { Count: > 0 } || request.SecretEnvironment is { Count: > 0 })
        {
            var status = await StatusAsync(ct);
            if (request.GitTransports is { Count: > 0 } && status.Protocol < GitTransportProtocol)
                throw new SandboxUnavailableException(GitUnsupported);
            if (request.SecretEnvironment is { Count: > 0 } && status.Protocol < SecretEnvironmentProtocol)
                throw new SandboxUnavailableException(SecretEnvironmentUnsupported);
        }
        return await Send(HttpMethod.Post, $"v1/workspaces/{Segment(workspace)}/runs", request, command + RunMargin, ReadBody<RunResult>, ct);
    }

    public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) =>
        Send(HttpMethod.Get, $"v1/workspaces/{Segment(workspace)}/files?path={Segment(path)}", null, FileOperation,
            (response, token) => ReadOrNull<FileContent>(response, token), ct);

    public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) =>
        Send(HttpMethod.Put, $"v1/workspaces/{Segment(workspace)}/files?path={Segment(path)}", request, FileWrite, ReadBody<WriteFileResult>, ct);

    public async Task<EditFileResult> EditFileAsync(string workspace, string path, EditFileRequest request, CancellationToken ct)
    {
        var outcome = await Send(HttpMethod.Post, $"v1/workspaces/{Segment(workspace)}/files/edit?path={Segment(path)}", request, FileWrite,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    var title = await ReadProblem(response, token) is { } p ? Text(p, "title", MaxTitleLength, cut: true) : null;
                    if (title == ExportProblems.NothingThere)
                        return new EditFileResult(EditFileOutcome.NotFound, 0, Error: $"There is no file at {path}.");
                    return null;
                }
                return await ReadBody<EditFileResult>(response, token);
            }, ct);
        if (outcome is not null) return outcome;

        // Fallback for an older sandbox without the /files/edit route.
        var file = await ReadFileAsync(workspace, path, ct);
        if (file is null) return new EditFileResult(EditFileOutcome.NotFound, 0, Error: $"There is no file at {path}.");
        if (file.Binary) return new EditFileResult(EditFileOutcome.Binary, 0, Error: $"{path} is not text and cannot be edited.");
        if (file.Cut || file.Size > SandboxLimits.MaxFileBytes)
            return new EditFileResult(EditFileOutcome.TooLarge, 0, Error: $"{path} is larger than the {SandboxLimits.MaxFileBytes:N0}-byte edit limit.");

        var patch = EditPatch.Apply(file.Text, path, request.OldText, request.NewText, request.ReplaceAll);
        if (patch.Kind != EditFileOutcome.Applied)
            return new EditFileResult(patch.Kind, 0, Error: patch.Error);

        var written = await WriteFileAsync(workspace, path, new WriteFileRequest(patch.UpdatedText!, request.Checkpoint), ct);
        return new EditFileResult(EditFileOutcome.Applied, patch.Replacements, written.Checkpoint, FirstLine: patch.FirstLine, LineDelta: patch.LineDelta);
    }

    public Task<SearchFilesResult> SearchFilesAsync(string workspace, SearchFilesRequest request, CancellationToken ct) =>
        Send(HttpMethod.Post, $"v1/workspaces/{Segment(workspace)}/search", request, FileOperation,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    var title = await ReadProblem(response, token) is { } p ? Text(p, "title", MaxTitleLength, cut: true) : null;
                    if (title == ExportProblems.NothingThere)
                        throw new SandboxBadRequestException($"There is no folder or file at {request.Path}.");
                    throw new SandboxUnavailableException("The sandbox is older than the core: update it to use search_files.");
                }
                return await ReadBody<SearchFilesResult>(response, token);
            }, ct);

    public async Task<StartProcessResult> StartProcessAsync(string workspace, StartProcessRequest request, CancellationToken ct)
    {
        if (request.GitTransports is { Count: > 0 } || request.SecretEnvironment is { Count: > 0 })
        {
            var status = await StatusAsync(ct);
            if (request.GitTransports is { Count: > 0 } && status.Protocol < GitTransportProtocol)
                throw new SandboxUnavailableException(GitUnsupported);
            if (request.SecretEnvironment is { Count: > 0 } && status.Protocol < SecretEnvironmentProtocol)
                throw new SandboxUnavailableException(SecretEnvironmentUnsupported);
        }
        return await Send(HttpMethod.Post, $"v1/workspaces/{Segment(workspace)}/processes", request, FileWrite,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new SandboxUnavailableException("The sandbox is older than the core: update it to use background processes.");
                return await ReadBody<StartProcessResult>(response, token);
            }, ct);
    }

    public Task<ProcessListResult> ListProcessesAsync(string workspace, CancellationToken ct) =>
        Send(HttpMethod.Get, $"v1/workspaces/{Segment(workspace)}/processes", null, FileOperation,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new SandboxUnavailableException("The sandbox is older than the core: update it to use background processes.");
                return await ReadBody<ProcessListResult>(response, token);
            }, ct);

    public Task<ProcessLogsResult?> GetProcessAsync(string workspace, string id, int tailLines, CancellationToken ct) =>
        Send(HttpMethod.Get, $"v1/workspaces/{Segment(workspace)}/processes/{Segment(id)}?tail={tailLines.ToString(CultureInfo.InvariantCulture)}",
            null, FileOperation, (response, token) => ReadOrNull<ProcessLogsResult>(response, token), ct);

    public Task<bool> SendProcessInputAsync(string workspace, string id, ProcessInputRequest request, CancellationToken ct) =>
        Send(HttpMethod.Post, $"v1/workspaces/{Segment(workspace)}/processes/{Segment(id)}/input", request, FileOperation,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NoContent) return true;
                if (response.StatusCode == HttpStatusCode.NotFound) return false;
                throw await Refusal(response, token);
            }, ct);

    public Task<BackgroundProcessInfo?> KillProcessAsync(string workspace, string id, CancellationToken ct) =>
        Send(HttpMethod.Post, $"v1/workspaces/{Segment(workspace)}/processes/{Segment(id)}/kill", null, FileOperation,
            (response, token) => ReadOrNull<BackgroundProcessInfo>(response, token), ct);

    public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) =>
        Send(HttpMethod.Get, $"v1/workspaces/{Segment(workspace)}/entries?path={Segment(path)}", null, FileOperation,
            (response, token) => ReadOrNull<FileListing>(response, token), ct);

    /// <summary>
    /// A restore the sandbox could not finish answers 500 with fixed text in its problem's <c>detail</c> (either nothing was
    /// changed, or the workspace is half restored and which checkpoint to restore next) and <c>halfRestored</c> saying which.
    /// Half restored is a <see cref="RestoreIncompleteException"/>; one the client stopped waiting for is a
    /// <see cref="RestoreTimedOutException"/>. The sandbox's text is the message when it is usable.
    /// </summary>
    public Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct) => RestoreAsync(workspace, checkpoint, false, ct);

    public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) =>
        Send(HttpMethod.Post, $"v1/workspaces/{Segment(workspace)}/checkpoints/{Segment(checkpoint)}/restore"
            + (replaceCopy ? $"?{RestoreQuery.ReplaceCopy}=true" : ""), null, Restore,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NoContent) return true;
                if (response.StatusCode == HttpStatusCode.NotFound) return false;
                if (response.StatusCode != HttpStatusCode.InternalServerError) throw await Refusal(response, token);
                var problem = await ReadProblem(response, token);
                var detail = problem is { } p ? Text(p, "detail", MaxRestoreDetailLength, cut: false) : null;
                if (problem is { } q && q.TryGetProperty("halfRestored", out var half) && half.ValueKind == JsonValueKind.True)
                    throw new RestoreIncompleteException(detail ?? RestoreHalfDone);
                throw detail is null ? new SandboxUnavailableException(Refused) : new SandboxUnavailableException(detail);
            }, ct, () => new RestoreTimedOutException());

    public Task<SandboxStatus> StatusAsync(CancellationToken ct) =>
        Send(HttpMethod.Get, "v1/status", null, Status, ReadBody<SandboxStatus>, ct);

    /// <summary>
    /// The sandbox's answer to a file in the workspace: headers within <see cref="ExportHeaders"/>, then the body as a
    /// stream the caller reads, bounded by the caller's own limits and disposes. A 404 titled "nothing there" is null; any
    /// other 404 is a sandbox that has no export route, which says it is older than the core. A 400 is the sandbox's own
    /// title. The size is the <c>Content-Length</c>, and an answer without one, or larger than asked for, is refused.
    /// </summary>
    /// <remarks>
    /// Only the wait for the headers is mapped and bounded. Reading the body is the caller's: a failure partway
    /// (<see cref="IOException"/>, <see cref="HttpRequestException"/>) reaches it as it is, unmapped, and a stalled body
    /// waits for ever. The caller must bound the read by time (its own token) and count the bytes it reads against
    /// <see cref="SandboxExport.Size"/>, since the size is only what the sandbox said.
    /// </remarks>
    public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) =>
        Send(HttpMethod.Get,
            $"v1/workspaces/{Segment(workspace)}/exports?{ExportQuery.Path}={Segment(path)}&{ExportQuery.Max}={maxBytes.ToString(CultureInfo.InvariantCulture)}",
            null, ExportHeaders,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    var title = await ReadProblem(response, token) is { } problem ? Text(problem, "title", MaxTitleLength, cut: true) : null;
                    if (title == ExportProblems.NothingThere) return null;
                    throw new SandboxUnavailableException(ExportUnsupported);
                }
                if (response.StatusCode != HttpStatusCode.OK) throw await Refusal(response, token);
                if (response.Content.Headers.ContentLength is not { } size || size < 0 || size > maxBytes)
                    throw new SandboxUnavailableException(Refused);
                return new SandboxExport(await response.Content.ReadAsStreamAsync(token), size, response);
            }, ct, keepsResponse: export => export is not null);

    public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) =>
        Send(HttpMethod.Get, $"v1/workspaces/{Segment(workspace)}/usage", null, Usage,
            async (response, token) =>
            {
                // These routes have no 404 of their own today (stop and delete answer 204, usage 200, zip 200 or 400), so every 404 is a sandbox without
                // the route. If one is ever added, title-check it here (as ExportAsync does) before reading a 404 as "older".
                if (response.StatusCode == HttpStatusCode.NotFound) throw new SandboxUnavailableException(LifecycleUnsupported);
                var usage = await ReadBody<WorkspaceUsage>(response, token);
                // A count below zero is not the sandbox's: it is not passed on.
                return usage is { Files: >= 0, Bytes: >= 0 } ? usage : throw new SandboxUnavailableException(Refused);
            }, ct);

    /// <summary>
    /// The workspace as one zip: the headers within <see cref="ZipHeaders"/>, then the body as a stream the caller reads. The
    /// sandbox answers a workspace over the most with a 400 titled <see cref="LifecycleProblems.ZipTooLarge"/> before any byte
    /// (<see cref="WorkspaceTooLargeException"/>); a zip that fails after its first byte is a connection the sandbox breaks, so
    /// the read throws.
    /// </summary>
    /// <remarks>
    /// Only the wait for the headers is mapped and bounded, as for <see cref="ExportAsync"/>. The body is never buffered, and
    /// a failure partway reaches the reader as it is: it must not treat a stream that ended early as a whole zip.
    /// </remarks>
    public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) =>
        Send(HttpMethod.Get, $"v1/workspaces/{Segment(workspace)}/zip", null, ZipHeaders,
            async (response, token) =>
            {
                // These routes have no 404 of their own today (stop and delete answer 204, usage 200, zip 200 or 400), so every 404 is a sandbox without
                // the route. If one is ever added, title-check it here (as ExportAsync does) before reading a 404 as "older".
                if (response.StatusCode == HttpStatusCode.NotFound) throw new SandboxUnavailableException(LifecycleUnsupported);
                if (response.StatusCode != HttpStatusCode.OK) throw await Refusal(response, token);
                return new SandboxZip(await response.Content.ReadAsStreamAsync(token), response);
            }, ct, keepsResponse: _ => true);

    public Task StopAsync(string workspace, CancellationToken ct) =>
        Send(HttpMethod.Post, $"v1/workspaces/{Segment(workspace)}/stop", null, Lifecycle, NoContent, ct);

    public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) =>
        Send(HttpMethod.Delete, $"v1/workspaces/{Segment(workspace)}", null, Lifecycle, NoContent, ct);

    public async Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)
    {
        // Each request is whole in itself: a failure partway leaves the earlier ones done, and a repeat of the call is safe.
        foreach (var chunk in ids.Chunk(SandboxLimits.MaxCheckpointIds))
            await Send(HttpMethod.Post, $"v1/workspaces/{Segment(workspace)}/checkpoints/delete", new DeleteCheckpointsRequest(chunk),
                Lifecycle, NoContent, ct);
    }

    public Task<IReadOnlyList<string>?> ListWorkspacesAsync(CancellationToken ct) =>
        Send(HttpMethod.Get, "v1/workspaces", null, Lifecycle,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                var list = await ReadBody<WorkspaceList>(response, token);
                return list.Workspaces ?? throw new SandboxUnavailableException(Refused);
            }, ct);

    /// <summary>A lifecycle route's answer: 204 is done, a 404 is a sandbox that has no such route, anything else is a refusal.</summary>
    private async Task<bool> NoContent(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.NoContent) return true;
        // These routes have no 404 of their own today (stop and delete answer 204, usage 200, zip 200 or 400), so every 404 is a sandbox without
        // the route. If one is ever added, title-check it here (as ExportAsync does) before reading a 404 as "older".
        if (response.StatusCode == HttpStatusCode.NotFound) throw new SandboxUnavailableException(LifecycleUnsupported);
        throw await Refusal(response, ct);
    }

    /// <summary>A sandbox from before the manifest route has none: its 404 is "no manifest", not an error.</summary>
    public Task<WorkspaceManifest?> ManifestAsync(string workspace, CancellationToken ct) =>
        Send(HttpMethod.Get, $"v1/workspaces/{Segment(workspace)}/manifest", null, Manifest,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                var manifest = await ReadBody<WorkspaceManifest>(response, token);
                // A body that is not a manifest (older sandbox, a proxy's page) is "none", like its missing route.
                return manifest.Entries is not null ? manifest : null;
            }, ct);

    public Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct) =>
        Send(HttpMethod.Get, $"v1/workspaces/{Segment(workspace)}/ports", null, Status,
            async (response, token) =>
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return new ListeningPorts([], Running: false);
                var result = await ReadBody<ListeningPorts>(response, token);
                return result.Ports is not null ? result : new ListeningPorts([], result.Running);
            }, ct);

    public async Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
    {
        if (!PreviewPort.IsAllowed(port)) throw new ArgumentOutOfRangeException(nameof(port), "That port cannot be previewed.");
        var baseUri = http.BaseAddress ?? throw new InvalidOperationException("Sandbox BaseAddress is not set.");
        var wsScheme = string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        var uri = new UriBuilder(new Uri(baseUri, $"v1/workspaces/{Segment(workspace)}/tcp/{port}")) { Scheme = wsScheme }.Uri;

        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {options.Value.Token}");
        ws.Options.CollectHttpResponseDetails = true;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await ws.ConnectAsync(uri, http, linked.Token);
            return WebSocketStream.Create(ws, WebSocketMessageType.Binary, ownsWebSocket: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ws.Dispose();
            throw;
        }
        catch (OperationCanceledException)
        {
            ws.Dispose();
            throw new SandboxUnavailableException(TookTooLong);
        }
        catch (Exception ex) when (FindUnavailable(ex) is { } unavailable)
        {
            ws.Dispose();
            throw unavailable;
        }
        catch (WebSocketException) when (ws.HttpStatusCode == HttpStatusCode.BadGateway)
        {
            ws.Dispose();
            throw new PreviewPortClosedException("Nothing is listening on that port.");
        }
        catch (WebSocketException) when (ws.HttpStatusCode == HttpStatusCode.BadRequest)
        {
            ws.Dispose();
            throw new SandboxUnavailableException(Refused);
        }
        catch (Exception)
        {
            ws.Dispose();
            throw new SandboxUnavailableException(CantBeReached);
        }
    }

    private static SandboxUnavailableException? FindUnavailable(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
            if (cur is SandboxUnavailableException u)
                return u;
        return null;
    }

    private static string Segment(string value) => Uri.EscapeDataString(value);

    /// <summary>
    /// One request, one deadline. The caller's token is linked in, so a call given up on aborts the HTTP request and the
    /// sandbox, seeing the connection drop, stops the command; that is a cancellation, not an unavailable sandbox.
    /// </summary>
    private async Task<T> Send<T>(
        HttpMethod method, string uri, object? body, TimeSpan budget,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken ct, Func<SandboxUnavailableException>? tooLong = null,
        Func<T, bool>? keepsResponse = null)
    {
        using var deadline = new CancellationTokenSource(budget, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        // Disposed here unless the result owns it (a download's body is read after this returns, and then disposed by its reader).
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.Token);
            if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var result = await read(response, linked.Token);
            if (keepsResponse?.Invoke(result) is true) response = null;
            return result;
        }
        catch (SandboxUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw tooLong?.Invoke() ?? new SandboxUnavailableException(TookTooLong);
        }
        catch (JsonException)
        {
            throw new SandboxUnavailableException(Refused);
        }
        catch (Exception)
        {
            // Connection refused, DNS, TLS, a reset: whatever the transport says is dropped, not copied. Nothing is chained.
            throw new SandboxUnavailableException(CantBeReached);
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task<T> ReadBody<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.OK) throw await Refusal(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new SandboxUnavailableException(Refused);
    }

    /// <summary>A 404 is "no such file or folder": null, not an error.</summary>
    private async Task<T?> ReadOrNull<T>(HttpResponseMessage response, CancellationToken ct) where T : class =>
        response.StatusCode == HttpStatusCode.NotFound ? null : await ReadBody<T>(response, ct);

    /// <summary>
    /// The fixed refusal; for a 400 (the sandbox's own validation title) and a 409 (its machine could not start for memory, a fixed
    /// sentence of sizes), the sandbox's title follows it. A 400 with a usable title is structured as a
    /// <see cref="SandboxBadRequestException"/>, so a caller can answer the request's own badness instead of an outage; the
    /// zip's over-sized 400 keeps its own exception, as before. A 503 whose body is <c>{"error": sentence}</c> (a sandbox with no backend:
    /// workspace tools are off) is that sentence alone, which names why.
    /// </summary>
    private async Task<SandboxUnavailableException> Refusal(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            return new SandboxUnavailableException(await ReadProblem(response, ct) is { } said && Text(said, "error", MaxErrorLength, cut: false) is { } error ? error : Refused);
        if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Conflict)) return new SandboxUnavailableException(Refused);
        var title = await ReadProblem(response, ct) is { } problem ? Text(problem, "title", MaxTitleLength, cut: true) : null;
        var message = title is null ? Refused : $"{Refused} {title}";
        if (title == LifecycleProblems.ZipTooLarge) return new WorkspaceTooLargeException(message);
        if (response.StatusCode == HttpStatusCode.BadRequest && title is not null) return new SandboxBadRequestException(title);
        return new SandboxUnavailableException(message);
    }

    /// <summary>The error body as a JSON object, read up to <see cref="MaxProblemBytes"/>; null when it is not one.</summary>
    private static async Task<JsonElement?> ReadProblem(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[MaxProblemBytes];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
                if (read == 0) break;
                length += read;
            }
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// One text member of a problem body, when it is the sandbox's own words: present, not blank, one line, and not carrying
    /// the token. Longer than <paramref name="max"/>: cut to it, or (when <paramref name="cut"/> is false) dropped, since a
    /// sentence that names what to do next is no use cut short. Null otherwise.
    /// </summary>
    private string? Text(JsonElement problem, string member, int max, bool cut)
    {
        if (!problem.TryGetProperty(member, out var element) || element.ValueKind != JsonValueKind.String) return null;
        var text = element.GetString()?.Trim();
        if (string.IsNullOrEmpty(text) || text.Any(char.IsControl)) return null;
        // The sandbox's own text never carries the token; text that does is not its own, and is dropped.
        if (options.Value.Token is { Length: > 0 } token && text.Contains(token, StringComparison.Ordinal)) return null;
        if (text.Length <= max) return text;
        return cut ? text[..max] : null;
    }
}

/// <summary>What <see cref="ISandboxClient"/> is when no sandbox is configured: every call says so.</summary>
internal sealed class NoSandboxClient : ISandboxClient
{
    public const string NotSetUp = "The sandbox isn't set up.";

    public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct) => Fail<RunResult>();
    public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => Fail<FileContent?>();
    public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => Fail<WriteFileResult>();
    public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => Fail<FileListing?>();
    public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => Fail<bool>();
    public Task<SandboxStatus> StatusAsync(CancellationToken ct) => Fail<SandboxStatus>();
    public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) => Fail<SandboxExport?>();
    public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => Fail<WorkspaceUsage>();
    public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => Fail<SandboxZip>();
    public Task StopAsync(string workspace, CancellationToken ct) => Fail<bool>();
    public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => Fail<bool>();
    public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) => Fail<bool>();
    public Task<IReadOnlyList<string>?> ListWorkspacesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>?>(null);
    public Task<EditFileResult> EditFileAsync(string workspace, string path, EditFileRequest request, CancellationToken ct) => Fail<EditFileResult>();
    public Task<SearchFilesResult> SearchFilesAsync(string workspace, SearchFilesRequest request, CancellationToken ct) => Fail<SearchFilesResult>();
    public Task<StartProcessResult> StartProcessAsync(string workspace, StartProcessRequest request, CancellationToken ct) => Fail<StartProcessResult>();
    public Task<ProcessListResult> ListProcessesAsync(string workspace, CancellationToken ct) => Fail<ProcessListResult>();
    public Task<ProcessLogsResult?> GetProcessAsync(string workspace, string id, int tailLines, CancellationToken ct) => Fail<ProcessLogsResult?>();
    public Task<bool> SendProcessInputAsync(string workspace, string id, ProcessInputRequest request, CancellationToken ct) => Fail<bool>();
    public Task<BackgroundProcessInfo?> KillProcessAsync(string workspace, string id, CancellationToken ct) => Fail<BackgroundProcessInfo?>();

    private static Task<T> Fail<T>() => Task.FromException<T>(new SandboxUnavailableException(NotSetUp));
}
