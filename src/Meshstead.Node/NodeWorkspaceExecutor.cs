using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Executes <c>ws_*</c> workspace tool invocations dispatched by <c>RoutingSandboxClient</c> over SignalR.
/// Enforces canonical symlink-resolved containment, unconditional <c>~/.config/meshstead-node</c> protection,
/// posture-scoped child environments (<c>Scrubbed</c>/<c>DevToolchain</c>/<c>Unconfined</c>), 384 KiB rune-safe
/// UTF-8 inline frame caps, Base64 binary export streaming up to 10 MiB, bounded background process groups
/// (8 per workspace / 16 total, 256 KiB ring buffers), idempotent Git worktrees, and non-destructive
/// <c>GitStash</c> checkpoints.
/// </summary>
public sealed class NodeWorkspaceExecutor : IAsyncDisposable
{
    private const int DefaultSearchMaxResults = 100;
    private const int MaxSearchLineLength = 500;
    private const int MaxFallbackSearchFileBytes = 2 * 1024 * 1024;
    private const int BinaryProbeBytes = 8 * 1024;
    private const int GitTimeoutSeconds = 30;
    private const int MaxRetainedExitedProcessesPerWorkspace = 16;

    private readonly NodePolicyHolder _policyHolder;
    private readonly string? _ownToken;
    private readonly TimeProvider _clock;
    private readonly bool _disableRipgrep;
    private readonly string? _ripgrepPath;
    private readonly SemaphoreSlim _worktreeLock = new(1, 1);
    private readonly Lock _procLock = new();
    private readonly Dictionary<string, TrackedProcess> _processes = new(StringComparer.Ordinal);

    private NodePolicy Policy => _policyHolder.Current;

    public NodeWorkspaceExecutor(
        NodePolicy policy,
        string? ownToken = null,
        TimeProvider? clock = null,
        bool disableRipgrep = false)
        : this(new NodePolicyHolder(policy), ownToken, clock, disableRipgrep) { }

    public NodeWorkspaceExecutor(
        NodePolicyHolder policyHolder,
        string? ownToken = null,
        TimeProvider? clock = null,
        bool disableRipgrep = false)
    {
        _policyHolder = policyHolder ?? throw new ArgumentNullException(nameof(policyHolder));
        _ownToken = ownToken;
        _clock = clock ?? TimeProvider.System;
        _disableRipgrep = disableRipgrep;
        _ripgrepPath = disableRipgrep ? null : FindExecutableOnPath("rg");
    }

    public async Task<NodeToolResponse> ExecuteAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (Policy.Profile == NodeDeviceProfile.LanBridge)
            return Error(request.CallKey, NodeToolErrorCode.PolicyOff, "Workspace tools are disabled in LanBridge profile.");

        try
        {
            return request.Tool switch
            {
                NodeWorkspaceToolNames.Run => await ExecuteRunAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.ReadFile => await ExecuteReadFileAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.WriteFile => await ExecuteWriteFileAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.EditFile => await ExecuteEditFileAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.List => await ExecuteListAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.SearchFiles => await ExecuteSearchFilesAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.ExportFile => await ExecuteExportFileAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.Usage => await ExecuteUsageAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.ProcessStart => await ExecuteProcessStartAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.ProcessList => ExecuteProcessList(request),
                NodeWorkspaceToolNames.ProcessGet => ExecuteProcessGet(request),
                NodeWorkspaceToolNames.ProcessInput => await ExecuteProcessInputAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.ProcessKill => ExecuteProcessKill(request),
                NodeWorkspaceToolNames.ProcessStopWorkspace => ExecuteProcessStopWorkspace(request),
                NodeWorkspaceToolNames.WorktreeRemove => await ExecuteWorktreeRemoveAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.CloneRemove => await ExecuteCloneRemoveAsync(request, ct).ConfigureAwait(false),
                NodeWorkspaceToolNames.GitCheckpoint => await ExecuteGitCheckpointAsync(request, ct).ConfigureAwait(false),
                _ => Error(request.CallKey, NodeToolErrorCode.InvalidArgs, $"Unknown workspace tool '{request.Tool}'."),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Error(request.CallKey, NodeToolErrorCode.Cancelled, "Workspace tool execution was cancelled.");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, Scrub(ex.Message));
        }
        catch (Exception ex)
        {
            return Error(request.CallKey, NodeToolErrorCode.InternalError, Scrub($"Workspace tool '{request.Tool}' failed: {ex.Message}"));
        }
    }

    // ---- Tool handlers ----

    private async Task<NodeToolResponse> ExecuteRunAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsRunArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_run arguments.");

        if (string.IsNullOrWhiteSpace(args.Command))
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Command is required.");

        if (Encoding.UTF8.GetByteCount(args.Command) > NodeLimits.MaxCommandBytes)
            return Error(request.CallKey, NodeToolErrorCode.TooLarge, $"Command exceeds {NodeLimits.MaxCommandBytes} bytes.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        var checkpointCreated = false;
        if (args.CheckpointMode == WsGitCheckpointMode.GitStash && !string.IsNullOrWhiteSpace(args.CheckpointId))
        {
            var cp = await TryCreateGitCheckpointAsync(target.ActiveDir, args.CheckpointId, ct).ConfigureAwait(false);
            checkpointCreated = cp.Created;
        }

        var env = BuildWorkspaceEnvironment();
        var timeoutSeconds = Math.Clamp(
            args.TimeoutSeconds > 0 ? args.TimeoutSeconds : NodeLimits.DefaultExecTimeoutSeconds,
            1,
            NodeLimits.MaxExecTimeoutSeconds);

        var keepStdinOpen = args.Stdin is not null;
        using var group = NodeProcessGroup.StartShell(args.Command, target.ActiveDir, env, keepStdinOpen);

        var budget = new OutputBudget(NodeLimits.MaxWorkspaceInlineUtf8Bytes);
        var stdoutTask = DrainPipeAsync(group.Process.StandardOutput.BaseStream, budget);
        var stderrTask = DrainPipeAsync(group.Process.StandardError.BaseStream, budget);

        Task? stdinTask = null;
        if (args.Stdin is not null)
        {
            stdinTask = Task.Run(async () =>
            {
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(args.Stdin);
                    await group.Process.StandardInput.BaseStream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                    await group.Process.StandardInput.BaseStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    try { group.Process.StandardInput.Close(); } catch { }
                }
            }, CancellationToken.None);
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var timedOut = false;
        var cancelled = false;
        try
        {
            await group.Process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested;
            cancelled = ct.IsCancellationRequested;
            group.Kill();
            try
            {
                await group.Process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(3))
                    .ConfigureAwait(false);
            }
            catch { }
        }

        if (stdinTask is not null)
        {
            try { await stdinTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        var rawStdout = "";
        var rawStderr = "";
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            rawStdout = Encoding.UTF8.GetString(stdoutTask.Result);
            rawStderr = Encoding.UTF8.GetString(stderrTask.Result);
        }
        catch
        {
            if (stdoutTask.IsCompletedSuccessfully) rawStdout = Encoding.UTF8.GetString(stdoutTask.Result);
            if (stderrTask.IsCompletedSuccessfully) rawStderr = Encoding.UTF8.GetString(stderrTask.Result);
        }

        if (cancelled)
            return Error(request.CallKey, NodeToolErrorCode.Cancelled, "Command execution was cancelled and its process group was terminated.");

        var (stdout, stderr, capCut) = TruncateCombinedUtf8(Scrub(rawStdout), Scrub(rawStderr), NodeLimits.MaxWorkspaceInlineUtf8Bytes);
        var exitCode = timedOut ? -1 : group.Process.ExitCode;
        var reply = new WsRunReply(
            exitCode,
            stdout,
            stderr,
            timedOut,
            OutputCut: budget.Truncated || capCut,
            CheckpointCreated: checkpointCreated);

        return OkJson(request.CallKey, reply, NodeProtocolJsonContext.Default.WsRunReply, truncated: reply.OutputCut);
    }

    private async Task<NodeToolResponse> ExecuteReadFileAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsReadFileArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_read_file arguments.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        if (!TryResolveContainedPath(target.ActiveDir, args.Path, allowEmptyAsRoot: false, out var canonicalPath, out var pathErr))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, pathErr!);

        if (Directory.Exists(canonicalPath))
            return Error(request.CallKey, NodeToolErrorCode.IsDirectory, $"Path is a directory: {args.Path}");

        if (!File.Exists(canonicalPath))
            return OkJson(request.CallKey, new WsReadFileReply(Found: false, Text: "", Size: 0, Cut: false, Binary: false), NodeProtocolJsonContext.Default.WsReadFileReply);

        long fileSize;
        byte[] buffer;
        int totalRead;
        var bytesCut = false;
        using (var fs = SafeFileOpener.OpenReadNoFollow(canonicalPath))
        {
            fileSize = fs.Length;
            var toRead = (int)Math.Min(fileSize, NodeLimits.MaxWorkspaceInlineUtf8Bytes + 1);
            buffer = new byte[toRead];
            totalRead = 0;
            while (totalRead < toRead)
            {
                var n = await fs.ReadAsync(buffer.AsMemory(totalRead, toRead - totalRead), ct).ConfigureAwait(false);
                if (n == 0) break;
                totalRead += n;
            }
        }

        if (totalRead > NodeLimits.MaxWorkspaceInlineUtf8Bytes)
        {
            totalRead = NodeLimits.MaxWorkspaceInlineUtf8Bytes;
            bytesCut = true;
        }
        else if (fileSize > NodeLimits.MaxWorkspaceInlineUtf8Bytes)
        {
            bytesCut = true;
        }

        var probeLen = Math.Min(totalRead, BinaryProbeBytes);
        if (Array.IndexOf(buffer, (byte)0, 0, probeLen) >= 0)
        {
            return OkJson(
                request.CallKey,
                new WsReadFileReply(Found: true, Text: "", Size: fileSize, Cut: false, Binary: true),
                NodeProtocolJsonContext.Default.WsReadFileReply);
        }

        var decoded = Encoding.UTF8.GetString(buffer, 0, totalRead);
        var scrubbed = Scrub(decoded);
        var (text, textCut) = TruncateUtf8(scrubbed, NodeLimits.MaxWorkspaceInlineUtf8Bytes);
        var cut = bytesCut || textCut;
        return OkJson(
            request.CallKey,
            new WsReadFileReply(Found: true, Text: text, Size: fileSize, Cut: cut, Binary: false),
            NodeProtocolJsonContext.Default.WsReadFileReply,
            truncated: cut);
    }

    private async Task<NodeToolResponse> ExecuteWriteFileAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsWriteFileArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_write_file arguments.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        if (!TryResolveContainedPath(target.ActiveDir, args.Path, allowEmptyAsRoot: false, out var canonicalPath, out var pathErr))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, pathErr!);

        if (Directory.Exists(canonicalPath))
            return Error(request.CallKey, NodeToolErrorCode.IsDirectory, $"Path is a directory: {args.Path}");

        var parentDir = Path.GetDirectoryName(canonicalPath);
        if (string.IsNullOrEmpty(parentDir))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, "Invalid target path.");

        var canonicalParent = NodePolicy.CanonicalizePath(parentDir, Policy.HomeDir);
        if (!NodePolicy.IsPathWithinPrefix(canonicalParent, target.ActiveDir) || Policy.IsPathInProtectedWorkspaceLocation(canonicalParent))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, "Target parent directory escapes workspace root or is protected.");

        var checkpointCreated = false;
        if (args.CheckpointMode == WsGitCheckpointMode.GitStash && !string.IsNullOrWhiteSpace(args.CheckpointId))
        {
            var cp = await TryCreateGitCheckpointAsync(target.ActiveDir, args.CheckpointId, ct).ConfigureAwait(false);
            checkpointCreated = cp.Created;
        }

        if (!Directory.Exists(canonicalParent))
            Directory.CreateDirectory(canonicalParent);

        // Re-verify canonical target immediately prior to opening with O_NOFOLLOW.
        if (!TryResolveContainedPath(target.ActiveDir, args.Path, allowEmptyAsRoot: false, out canonicalPath, out pathErr))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, pathErr!);

        var bytes = Encoding.UTF8.GetBytes(args.Text ?? "");
        using (var fs = SafeFileOpener.OpenWriteNoFollow(canonicalPath, truncate: true))
        {
            await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
        }

        return OkJson(request.CallKey, new WsWriteFileReply(checkpointCreated), NodeProtocolJsonContext.Default.WsWriteFileReply);
    }

    private async Task<NodeToolResponse> ExecuteEditFileAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsEditFileArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_edit_file arguments.");

        if (args.Edits is null || args.Edits.Count == 0)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "At least one edit is required.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        if (!TryResolveContainedPath(target.ActiveDir, args.Path, allowEmptyAsRoot: false, out var canonicalPath, out var pathErr))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, pathErr!);

        if (!File.Exists(canonicalPath))
            return Error(request.CallKey, NodeToolErrorCode.NotFound, $"File not found: {args.Path}");

        string content;
        using (var fs = SafeFileOpener.OpenReadNoFollow(canonicalPath))
        {
            if (fs.Length > 10 * 1024 * 1024)
                return Error(request.CallKey, NodeToolErrorCode.TooLarge, "File exceeds 10 MiB edit limit.");
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }

        var replacements = 0;
        var updated = content;
        foreach (var edit in args.Edits)
        {
            if (string.IsNullOrEmpty(edit.OldText))
                return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Edit oldText cannot be empty.");

            var count = CountOccurrences(updated, edit.OldText);
            if (count == 0)
                return Error(request.CallKey, NodeToolErrorCode.NoMatch, "Could not find target text to replace.");
            if (!edit.ReplaceAll && count > 1)
                return Error(request.CallKey, NodeToolErrorCode.AmbiguousMatch, $"Target text matched {count} times; provide more context or set replaceAll=true.");

            if (edit.ReplaceAll)
            {
                updated = updated.Replace(edit.OldText, edit.NewText ?? "", StringComparison.Ordinal);
                replacements += count;
            }
            else
            {
                var idx = updated.IndexOf(edit.OldText, StringComparison.Ordinal);
                updated = string.Concat(updated.AsSpan(0, idx), edit.NewText ?? "", updated.AsSpan(idx + edit.OldText.Length));
                replacements += 1;
            }
        }

        var checkpointCreated = false;
        if (args.CheckpointMode == WsGitCheckpointMode.GitStash && !string.IsNullOrWhiteSpace(args.CheckpointId))
        {
            var cp = await TryCreateGitCheckpointAsync(target.ActiveDir, args.CheckpointId, ct).ConfigureAwait(false);
            checkpointCreated = cp.Created;
        }

        // Re-verify canonical containment immediately prior to O_NOFOLLOW write.
        if (!TryResolveContainedPath(target.ActiveDir, args.Path, allowEmptyAsRoot: false, out canonicalPath, out pathErr))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, pathErr!);

        var bytes = Encoding.UTF8.GetBytes(updated);
        using (var fs = SafeFileOpener.OpenWriteNoFollow(canonicalPath, truncate: true))
        {
            await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
        }

        return OkJson(request.CallKey, new WsEditFileReply(replacements, checkpointCreated), NodeProtocolJsonContext.Default.WsEditFileReply);
    }

    private async Task<NodeToolResponse> ExecuteListAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsListArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_list arguments.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        if (!TryResolveContainedPath(target.ActiveDir, args.Path, allowEmptyAsRoot: true, out var canonicalDir, out var pathErr))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, pathErr!);

        if (!Directory.Exists(canonicalDir))
            return OkJson(request.CallKey, new WsListReply(Found: false, Entries: [], Cut: false), NodeProtocolJsonContext.Default.WsListReply);

        var dirInfo = new DirectoryInfo(canonicalDir);
        var entries = new List<WsFileEntry>();
        var cut = false;

        foreach (var item in dirInfo.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            if (entries.Count >= NodeLimits.MaxWorkspaceListEntries)
            {
                cut = true;
                break;
            }

            string kind;
            long size = 0;
            if (item.LinkTarget is not null)
            {
                kind = "link";
            }
            else if (item is DirectoryInfo)
            {
                kind = "dir";
            }
            else if (item is FileInfo fi)
            {
                kind = "file";
                size = fi.Length;
            }
            else
            {
                kind = "other";
            }

            entries.Add(new WsFileEntry(item.Name, kind, size));
        }

        return OkJson(request.CallKey, new WsListReply(Found: true, entries, cut), NodeProtocolJsonContext.Default.WsListReply, truncated: cut);
    }

    private async Task<NodeToolResponse> ExecuteSearchFilesAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsSearchFilesArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_search_files arguments.");

        if (string.IsNullOrEmpty(args.Pattern))
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Search pattern is required.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        if (!TryResolveContainedPath(target.ActiveDir, args.Path, allowEmptyAsRoot: true, out var canonicalSearchDir, out var pathErr))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, pathErr!);

        if (!Directory.Exists(canonicalSearchDir) && !File.Exists(canonicalSearchDir))
            return OkJson(request.CallKey, new WsSearchFilesReply([], Truncated: false), NodeProtocolJsonContext.Default.WsSearchFilesReply);

        var maxResults = Math.Clamp(
            args.MaxResults <= 0 ? DefaultSearchMaxResults : args.MaxResults,
            1,
            NodeLimits.MaxWorkspaceSearchResults);

        WsSearchFilesReply reply;
        if (!_disableRipgrep && _ripgrepPath is not null)
        {
            reply = await SearchWithRipgrepAsync(_ripgrepPath, target.ActiveDir, canonicalSearchDir, args, maxResults, ct).ConfigureAwait(false);
        }
        else
        {
            reply = SearchManagedFallback(target.ActiveDir, canonicalSearchDir, args, maxResults, ct);
        }

        return OkJson(request.CallKey, reply, NodeProtocolJsonContext.Default.WsSearchFilesReply, truncated: reply.Truncated);
    }

    private async Task<WsSearchFilesReply> SearchWithRipgrepAsync(
        string rgPath,
        string activeBase,
        string searchTarget,
        WsSearchFilesArgs args,
        int maxResults,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = rgPath,
            WorkingDirectory = activeBase,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment.Clear();
        foreach (var (k, v) in BuildWorkspaceEnvironment())
        {
            if (string.Equals(k, "RIPGREP_CONFIG_PATH", StringComparison.OrdinalIgnoreCase))
                continue;
            psi.Environment[k] = v;
        }

        psi.ArgumentList.Add("--no-config");
        psi.ArgumentList.Add("--no-follow");
        psi.ArgumentList.Add("--line-number");
        psi.ArgumentList.Add("--no-heading");
        psi.ArgumentList.Add("--color=never");
        psi.ArgumentList.Add(args.CaseSensitive ? "--case-sensitive" : "--ignore-case");
        if (args.FixedStrings)
            psi.ArgumentList.Add("--fixed-strings");
        psi.ArgumentList.Add("--glob");
        psi.ArgumentList.Add("!.git/**");
        psi.ArgumentList.Add("--glob");
        psi.ArgumentList.Add("!.meshstead/worktrees/**");
        psi.ArgumentList.Add("--glob");
        psi.ArgumentList.Add("!node_modules/**");
        psi.ArgumentList.Add("--glob");
        psi.ArgumentList.Add("!bin/**");
        psi.ArgumentList.Add("--glob");
        psi.ArgumentList.Add("!obj/**");
        if (!string.IsNullOrWhiteSpace(args.IncludeGlob))
        {
            psi.ArgumentList.Add("--glob");
            psi.ArgumentList.Add(args.IncludeGlob.Trim());
        }
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(args.Pattern);
        psi.ArgumentList.Add(searchTarget);

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            return SearchManagedFallback(activeBase, searchTarget, args, maxResults, ct);

        try { proc.StandardInput.Close(); } catch { }

        var matches = new List<WsSearchMatch>();
        var truncated = false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            while (await proc.StandardOutput.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false) is { } line)
            {
                if (matches.Count >= maxResults)
                {
                    truncated = true;
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    break;
                }

                var parsed = ParseRipgrepLine(line, activeBase);
                if (parsed is not null)
                    matches.Add(parsed);
            }

            if (!proc.HasExited)
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            truncated = true;
        }

        // Exit code 2 means rg rejected regex/args; fall back to managed search if nothing matched.
        if (proc.HasExited && proc.ExitCode == 2 && matches.Count == 0 && !truncated)
            return SearchManagedFallback(activeBase, searchTarget, args, maxResults, ct);

        return new WsSearchFilesReply(matches, truncated);
    }

    private WsSearchMatch? ParseRipgrepLine(string line, string activeBase)
    {
        if (string.IsNullOrEmpty(line)) return null;

        // Handle optional Windows drive prefix (e.g. C:\foo\bar:12:text).
        var startSearch = OperatingSystem.IsWindows() && line.Length > 2 && line[1] == ':' ? 2 : 0;
        var firstColon = line.IndexOf(':', startSearch);
        if (firstColon <= 0) return null;
        var secondColon = line.IndexOf(':', firstColon + 1);
        if (secondColon <= firstColon + 1) return null;

        var rawPath = line[..firstColon];
        if (!int.TryParse(line.AsSpan(firstColon + 1, secondColon - firstColon - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNo))
            return null;

        string canonical;
        try
        {
            var candidate = Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(activeBase, rawPath);
            canonical = NodePolicy.CanonicalizePath(candidate, Policy.HomeDir);
        }
        catch
        {
            return null;
        }

        if (!NodePolicy.IsPathWithinPrefix(canonical, activeBase) || Policy.IsPathInProtectedWorkspaceLocation(canonical))
            return null;

        var relPath = ToRelativeSlashPath(activeBase, canonical);
        var text = Scrub(line[(secondColon + 1)..]);
        if (text.Length > MaxSearchLineLength)
            text = text[..MaxSearchLineLength];

        return new WsSearchMatch(relPath, lineNo, text);
    }

    private WsSearchFilesReply SearchManagedFallback(
        string activeBase,
        string searchTarget,
        WsSearchFilesArgs args,
        int maxResults,
        CancellationToken ct)
    {
        var matches = new List<WsSearchMatch>();
        var truncated = false;
        Regex? regex = null;
        if (!args.FixedStrings)
        {
            var opts = RegexOptions.CultureInvariant | (args.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
            try
            {
                regex = new Regex(args.Pattern, opts, TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException)
            {
                return new WsSearchFilesReply([], Truncated: false);
            }
        }

        var comparison = args.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var globRegex = !string.IsNullOrWhiteSpace(args.IncludeGlob) ? CompileSimpleGlob(args.IncludeGlob.Trim()) : null;

        IEnumerable<string> files;
        if (File.Exists(searchTarget))
        {
            files = [searchTarget];
        }
        else
        {
            files = EnumerateSearchableFiles(searchTarget, activeBase);
        }

        foreach (var filePath in files)
        {
            ct.ThrowIfCancellationRequested();
            if (matches.Count >= maxResults)
            {
                truncated = true;
                break;
            }

            var canonical = NodePolicy.CanonicalizePath(filePath, Policy.HomeDir);
            if (!NodePolicy.IsPathWithinPrefix(canonical, activeBase) || Policy.IsPathInProtectedWorkspaceLocation(canonical))
                continue;

            var rel = ToRelativeSlashPath(activeBase, canonical);
            if (globRegex is not null && !globRegex.IsMatch(rel) && !globRegex.IsMatch(Path.GetFileName(canonical)))
                continue;

            FileInfo fi;
            try
            {
                fi = new FileInfo(canonical);
                if (!fi.Exists || fi.Length > MaxFallbackSearchFileBytes || fi.LinkTarget is not null)
                    continue;
            }
            catch
            {
                continue;
            }

            try
            {
                using var fs = SafeFileOpener.OpenReadNoFollow(canonical);
                var probeLen = (int)Math.Min(fs.Length, BinaryProbeBytes);
                var probe = new byte[probeLen];
                var n = fs.Read(probe, 0, probeLen);
                if (Array.IndexOf(probe, (byte)0, 0, n) >= 0)
                    continue;

                fs.Position = 0;
                using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var lineNo = 0;
                while (reader.ReadLine() is { } line)
                {
                    lineNo++;
                    var hit = args.FixedStrings
                        ? line.Contains(args.Pattern, comparison)
                        : regex!.IsMatch(line);
                    if (!hit) continue;

                    if (matches.Count >= maxResults)
                    {
                        truncated = true;
                        break;
                    }

                    var scrubbed = Scrub(line);
                    if (scrubbed.Length > MaxSearchLineLength)
                        scrubbed = scrubbed[..MaxSearchLineLength];
                    matches.Add(new WsSearchMatch(rel, lineNo, scrubbed));
                }
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }
            catch
            {
                continue;
            }
        }

        return new WsSearchFilesReply(matches, truncated);
    }

    private IEnumerable<string> EnumerateSearchableFiles(string startDir, string activeBase)
    {
        var stack = new Stack<string>();
        stack.Push(startDir);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal);
            }
            catch
            {
                continue;
            }

            var subdirs = new List<string>();
            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null)
                    continue;

                if (entry is DirectoryInfo di)
                {
                    if (ShouldSkipDirectory(di.Name, di.FullName, activeBase))
                        continue;
                    subdirs.Add(di.FullName);
                }
                else if (entry is FileInfo fi)
                {
                    yield return fi.FullName;
                }
            }

            for (var i = subdirs.Count - 1; i >= 0; i--)
                stack.Push(subdirs[i]);
        }
    }

    private static bool ShouldSkipDirectory(string name, string fullPath, string activeBase)
    {
        if (name is ".git" or "node_modules" or "bin" or "obj")
            return true;

        if (string.Equals(name, "worktrees", StringComparison.Ordinal))
        {
            var parent = Path.GetDirectoryName(fullPath);
            if (parent is not null && string.Equals(Path.GetFileName(parent), ".meshstead", StringComparison.Ordinal))
                return true;
        }

        var worktreesRoot = Path.Combine(activeBase, ".meshstead", "worktrees");
        return NodePolicy.IsPathWithinPrefix(fullPath, worktreesRoot);
    }

    private async Task<NodeToolResponse> ExecuteExportFileAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsExportFileArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_export_file arguments.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        if (!TryResolveContainedPath(target.ActiveDir, args.Path, allowEmptyAsRoot: false, out var canonicalPath, out var pathErr))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, pathErr!);

        if (Directory.Exists(canonicalPath))
            return Error(request.CallKey, NodeToolErrorCode.IsDirectory, $"Path is a directory: {args.Path}");

        if (!File.Exists(canonicalPath))
            return OkJson(request.CallKey, new WsExportFileReply(Found: false, Size: 0, TooLarge: false), NodeProtocolJsonContext.Default.WsExportFileReply);

        var maxBytes = Math.Min(
            args.MaxBytes > 0 ? args.MaxBytes : NodeLimits.MaxScreenshotBytes,
            NodeLimits.MaxScreenshotBytes);

        byte[] data;
        long size;
        using (var fs = SafeFileOpener.OpenReadNoFollow(canonicalPath))
        {
            size = fs.Length;
            if (size > maxBytes)
            {
                return OkJson(
                    request.CallKey,
                    new WsExportFileReply(Found: true, Size: size, TooLarge: true),
                    NodeProtocolJsonContext.Default.WsExportFileReply);
            }

            data = new byte[size];
            var offset = 0;
            while (offset < data.Length)
            {
                var n = await fs.ReadAsync(data.AsMemory(offset, data.Length - offset), ct).ConfigureAwait(false);
                if (n == 0) break;
                offset += n;
            }
            if (offset < data.Length)
                Array.Resize(ref data, offset);
        }

        var json = JsonSerializer.Serialize(
            new WsExportFileReply(Found: true, Size: data.Length, TooLarge: false),
            NodeProtocolJsonContext.Default.WsExportFileReply);

        return new NodeToolResponse(
            request.CallKey,
            Ok: true,
            Content: json,
            HasBinary: data.Length > 0,
            BinaryMediaType: "application/octet-stream",
            BinaryLength: data.Length)
        {
            BinaryData = data.Length > 0 ? data : null,
        };
    }

    private async Task<NodeToolResponse> ExecuteUsageAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsUsageArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_usage arguments.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        long files = 0;
        long bytes = 0;
        var cut = false;
        var stack = new Stack<string>();
        stack.Push(target.ActiveDir);

        while (stack.Count > 0 && !cut)
        {
            var dir = stack.Pop();
            IEnumerable<FileSystemInfo> items;
            try
            {
                items = new DirectoryInfo(dir).EnumerateFileSystemInfos();
            }
            catch
            {
                continue;
            }

            foreach (var item in items)
            {
                if (item.LinkTarget is not null)
                    continue;

                if (item is DirectoryInfo di)
                {
                    if (di.Name == ".git")
                        continue;
                    if (args.Mode == WsTargetMode.Direct && string.Equals(di.Name, "worktrees", StringComparison.Ordinal))
                    {
                        var parent = Path.GetDirectoryName(di.FullName);
                        if (parent is not null && string.Equals(Path.GetFileName(parent), ".meshstead", StringComparison.Ordinal))
                            continue;
                    }
                    stack.Push(di.FullName);
                }
                else if (item is FileInfo fi)
                {
                    files++;
                    bytes += fi.Length;
                    if (files >= NodeLimits.MaxWorkspaceUsageFiles)
                    {
                        cut = true;
                        break;
                    }
                }
            }
        }

        return OkJson(request.CallKey, new WsUsageReply(files, bytes, cut), NodeProtocolJsonContext.Default.WsUsageReply, truncated: cut);
    }

    private async Task<NodeToolResponse> ExecuteProcessStartAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsProcessStartArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_process_start arguments.");

        if (string.IsNullOrWhiteSpace(args.Command))
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Command is required.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        var workDir = target.ActiveDir;
        var relWorkDir = ".";
        if (!string.IsNullOrWhiteSpace(args.WorkingDirectory))
        {
            if (!TryResolveContainedPath(target.ActiveDir, args.WorkingDirectory, allowEmptyAsRoot: true, out var canonicalWorkDir, out var pathErr))
                return Error(request.CallKey, NodeToolErrorCode.PathDenied, pathErr!);
            if (!Directory.Exists(canonicalWorkDir))
                return Error(request.CallKey, NodeToolErrorCode.NotFound, $"Working directory does not exist: {args.WorkingDirectory}");
            workDir = canonicalWorkDir;
            relWorkDir = ToRelativeSlashPath(target.ActiveDir, canonicalWorkDir);
        }

        lock (_procLock)
        {
            var totalRunning = 0;
            var wsRunning = 0;
            foreach (var p in _processes.Values)
            {
                if (!p.IsRunning) continue;
                totalRunning++;
                if (string.Equals(p.WorkspaceKey, args.WorkspaceKey, StringComparison.Ordinal))
                    wsRunning++;
            }

            if (wsRunning >= NodeLimits.MaxWorkspaceProcessesPerWorkspace)
                return Error(request.CallKey, NodeToolErrorCode.TooLarge, $"Workspace process limit reached ({NodeLimits.MaxWorkspaceProcessesPerWorkspace} concurrent).");
            if (totalRunning >= NodeLimits.MaxWorkspaceProcessesTotal)
                return Error(request.CallKey, NodeToolErrorCode.TooLarge, $"Daemon process limit reached ({NodeLimits.MaxWorkspaceProcessesTotal} concurrent).");
        }

        var procId = "wp_" + Guid.NewGuid().ToString("N")[..12];
        var env = BuildWorkspaceEnvironment();
        var group = NodeProcessGroup.StartShell(args.Command, workDir, env, keepStdinOpen: true);
        var startedAt = _clock.GetUtcNow();
        var tracked = new TrackedProcess(procId, args.WorkspaceKey, args.Command, relWorkDir, group, startedAt, _clock);

        lock (_procLock)
        {
            PruneExitedLocked(args.WorkspaceKey);
            _processes[procId] = tracked;
        }

        tracked.StartMonitoring();
        return OkJson(request.CallKey, tracked.ToInfo(), NodeProtocolJsonContext.Default.WsProcessInfoReply);
    }

    private NodeToolResponse ExecuteProcessList(NodeToolRequest request)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsProcessListArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_process_list arguments.");

        List<WsProcessInfoReply> list;
        lock (_procLock)
        {
            list = _processes.Values
                .Where(p => string.Equals(p.WorkspaceKey, args.WorkspaceKey, StringComparison.Ordinal))
                .OrderByDescending(p => p.StartedAt)
                .Select(p => p.ToInfo())
                .ToList();
        }

        return OkJson(request.CallKey, new WsProcessListReply(list), NodeProtocolJsonContext.Default.WsProcessListReply);
    }

    private NodeToolResponse ExecuteProcessGet(NodeToolRequest request)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsProcessGetArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_process_get arguments.");

        TrackedProcess? tracked;
        lock (_procLock)
        {
            _processes.TryGetValue(args.ProcessId, out tracked);
            if (tracked is not null && !string.Equals(tracked.WorkspaceKey, args.WorkspaceKey, StringComparison.Ordinal))
                tracked = null;
        }

        if (tracked is null)
            return OkJson(request.CallKey, new WsProcessGetReply(false, null, "", "", false), NodeProtocolJsonContext.Default.WsProcessGetReply);

        var tailLines = args.TailLines <= 0 ? 100 : Math.Min(args.TailLines, 5_000);
        var (rawStdout, outOverflow) = tracked.ReadStdout(tailLines);
        var (rawStderr, errOverflow) = tracked.ReadStderr(tailLines);
        var (stdout, stderr, capCut) = TruncateCombinedUtf8(Scrub(rawStdout), Scrub(rawStderr), NodeLimits.MaxWorkspaceInlineUtf8Bytes);
        var truncated = outOverflow || errOverflow || capCut;

        return OkJson(
            request.CallKey,
            new WsProcessGetReply(true, tracked.ToInfo(), stdout, stderr, truncated),
            NodeProtocolJsonContext.Default.WsProcessGetReply,
            truncated: truncated);
    }

    private async Task<NodeToolResponse> ExecuteProcessInputAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsProcessInputArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_process_input arguments.");

        TrackedProcess? tracked;
        lock (_procLock)
        {
            _processes.TryGetValue(args.ProcessId, out tracked);
            if (tracked is not null && !string.Equals(tracked.WorkspaceKey, args.WorkspaceKey, StringComparison.Ordinal))
                tracked = null;
        }

        if (tracked is null)
            return OkJson(request.CallKey, new WsProcessInputReply(Accepted: false), NodeProtocolJsonContext.Default.WsProcessInputReply);

        var accepted = await tracked.SendInputAsync(args.Data ?? "", args.CloseStdin, ct).ConfigureAwait(false);
        return OkJson(request.CallKey, new WsProcessInputReply(accepted), NodeProtocolJsonContext.Default.WsProcessInputReply);
    }

    private NodeToolResponse ExecuteProcessKill(NodeToolRequest request)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsProcessKillArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_process_kill arguments.");

        TrackedProcess? tracked;
        lock (_procLock)
        {
            _processes.TryGetValue(args.ProcessId, out tracked);
            if (tracked is not null && !string.Equals(tracked.WorkspaceKey, args.WorkspaceKey, StringComparison.Ordinal))
                tracked = null;
        }

        if (tracked is null)
            return OkJson(request.CallKey, new WsProcessKillReply(Stopped: false), NodeProtocolJsonContext.Default.WsProcessKillReply);

        var stopped = tracked.Stop();
        return OkJson(request.CallKey, new WsProcessKillReply(stopped), NodeProtocolJsonContext.Default.WsProcessKillReply);
    }

    private NodeToolResponse ExecuteProcessStopWorkspace(NodeToolRequest request)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsProcessStopWorkspaceArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_process_stop_workspace arguments.");

        var count = StopWorkspaceProcesses(args.WorkspaceKey);
        return OkJson(request.CallKey, new WsProcessStopWorkspaceReply(count), NodeProtocolJsonContext.Default.WsProcessStopWorkspaceReply);
    }

    private async Task<NodeToolResponse> ExecuteWorktreeRemoveAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsWorktreeRemoveArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_worktree_remove arguments.");

        if (Policy.CloneOnly)
            return Error(request.CallKey, NodeToolErrorCode.PolicyOff, "This node is running in --clone isolation mode; worktree removal is disabled.");

        StopWorkspaceProcesses(args.WorkspaceKey);

        if (!Policy.TryResolveWorkspaceRoot(args.RootAlias, out var canonicalRoot, out var isGitRepo, out var rootErr))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, rootErr!);

        var worktreeBase = NodePolicy.CanonicalizePath(Path.Combine(canonicalRoot, ".meshstead", "worktrees"), Policy.HomeDir);
        var safeSlug = BuildSafeWorktreeSlug(args.WorkspaceKey);
        var worktreeDir = NodePolicy.CanonicalizePath(Path.Combine(worktreeBase, safeSlug), Policy.HomeDir);

        // [P0] Strict containment check: NEVER delete the main repository or anything outside .meshstead/worktrees/.
        if (!NodePolicy.IsPathStrictlyWithinPrefix(worktreeDir, worktreeBase)
            || !NodePolicy.IsPathStrictlyWithinPrefix(worktreeDir, canonicalRoot))
        {
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, "Refusing to remove path outside .meshstead/worktrees/.");
        }

        await _worktreeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(worktreeDir))
            {
                if (isGitRepo)
                    await RunGitAsync(canonicalRoot, ["worktree", "prune"], ct).ConfigureAwait(false);
                return OkJson(request.CallKey, new WsWorktreeRemoveReply(Removed: false), NodeProtocolJsonContext.Default.WsWorktreeRemoveReply);
            }

            if (isGitRepo)
                await RunGitAsync(canonicalRoot, ["worktree", "remove", "--force", worktreeDir], ct).ConfigureAwait(false);

            if (Directory.Exists(worktreeDir))
            {
                // Re-verify canonical containment before recursive delete fallback.
                var reCanonical = NodePolicy.CanonicalizePath(worktreeDir, Policy.HomeDir);
                if (NodePolicy.IsPathStrictlyWithinPrefix(reCanonical, worktreeBase))
                    Directory.Delete(reCanonical, recursive: true);
            }

            if (isGitRepo)
                await RunGitAsync(canonicalRoot, ["worktree", "prune"], ct).ConfigureAwait(false);

            return OkJson(request.CallKey, new WsWorktreeRemoveReply(Removed: true), NodeProtocolJsonContext.Default.WsWorktreeRemoveReply);
        }
        finally
        {
            _worktreeLock.Release();
        }
    }

    private async Task<NodeToolResponse> ExecuteCloneRemoveAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsCloneRemoveArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_clone_remove arguments.");

        StopWorkspaceProcesses(args.WorkspaceKey);

        if (string.IsNullOrWhiteSpace(args.WorkspaceKey) || !NodeWorkspaceAlias.TryNormalize(args.RootAlias, out var normalizedAlias))
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Valid workspaceKey and rootAlias are required.");

        var cloneBase = NodePolicy.CanonicalizePath(NodeClonePaths.ResolveClonesRootPath(Policy.HomeDir), Policy.HomeDir);
        var slug = NodeClonePaths.BuildCloneSlug(normalizedAlias, args.WorkspaceKey);
        var rawCloneDir = Path.Combine(cloneBase, slug);

        if (IsDirectorySymlink(rawCloneDir))
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, "Refusing to remove symlinked clone directory.");

        var cloneDir = NodePolicy.CanonicalizePath(rawCloneDir, Policy.HomeDir);
        if (!NodePolicy.IsPathStrictlyWithinPrefix(cloneDir, cloneBase)
            || Policy.IsPathInProtectedWorkspaceLocation(cloneDir))
        {
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, "Refusing to remove path outside ~/.local/share/meshstead-node/clones/.");
        }

        await _worktreeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(cloneDir))
                return OkJson(request.CallKey, new WsCloneRemoveReply(Removed: false), NodeProtocolJsonContext.Default.WsCloneRemoveReply);

            var reCanonical = NodePolicy.CanonicalizePath(rawCloneDir, Policy.HomeDir);
            if (!NodePolicy.IsPathStrictlyWithinPrefix(reCanonical, cloneBase)
                || Policy.IsPathInProtectedWorkspaceLocation(reCanonical)
                || IsDirectorySymlink(rawCloneDir))
            {
                return Error(request.CallKey, NodeToolErrorCode.PathDenied, "Refusing to remove path outside ~/.local/share/meshstead-node/clones/.");
            }

            Directory.Delete(reCanonical, recursive: true);
            return OkJson(request.CallKey, new WsCloneRemoveReply(Removed: true), NodeProtocolJsonContext.Default.WsCloneRemoveReply);
        }
        finally
        {
            _worktreeLock.Release();
        }
    }

    private async Task<NodeToolResponse> ExecuteGitCheckpointAsync(NodeToolRequest request, CancellationToken ct)
    {
        if (!TryDeserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.WsGitCheckpointArgs, out var args) || args is null)
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid ws_git_checkpoint arguments.");

        if (string.IsNullOrWhiteSpace(args.CheckpointId))
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "CheckpointId is required.");

        var target = await ResolveWorkspaceTargetAsync(args.WorkspaceKey, args.RootAlias, args.Mode, args.WorktreeBranch, ct).ConfigureAwait(false);
        if (!target.Ok)
            return Error(request.CallKey, target.ErrorCode, target.Error!);

        var (created, sha) = await TryCreateGitCheckpointAsync(target.ActiveDir, args.CheckpointId, ct).ConfigureAwait(false);
        return OkJson(request.CallKey, new WsGitCheckpointReply(created, sha), NodeProtocolJsonContext.Default.WsGitCheckpointReply);
    }

    // ---- Process management ----

    public int StopWorkspaceProcesses(string workspaceKey)
    {
        List<TrackedProcess> toStop;
        lock (_procLock)
        {
            toStop = _processes.Values
                .Where(p => string.Equals(p.WorkspaceKey, workspaceKey, StringComparison.Ordinal) && p.IsRunning)
                .ToList();
        }

        var count = 0;
        foreach (var p in toStop)
        {
            if (p.Stop()) count++;
        }
        return count;
    }

    public int StopAllProcesses()
    {
        List<TrackedProcess> toStop;
        lock (_procLock)
            toStop = _processes.Values.Where(p => p.IsRunning).ToList();

        var count = 0;
        foreach (var p in toStop)
        {
            if (p.Stop()) count++;
        }
        return count;
    }

    public ValueTask DisposeAsync()
    {
        StopAllProcesses();
        lock (_procLock)
        {
            foreach (var p in _processes.Values)
                p.Dispose();
            _processes.Clear();
        }
        _worktreeLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private void PruneExitedLocked(string workspaceKey)
    {
        var exited = _processes.Values
            .Where(p => string.Equals(p.WorkspaceKey, workspaceKey, StringComparison.Ordinal) && !p.IsRunning)
            .OrderByDescending(p => p.ExitedAt ?? p.StartedAt)
            .Skip(MaxRetainedExitedProcessesPerWorkspace)
            .ToList();
        foreach (var old in exited)
        {
            _processes.Remove(old.ProcessId);
            old.Dispose();
        }
    }

    // ---- Workspace target, containment & Git helpers ----

    private sealed record TargetResolution(bool Ok, string ActiveDir, string CanonicalRoot, bool IsGitRepo, NodeToolErrorCode ErrorCode, string? Error);

    /// <summary>
    /// Resolves a configured workspace root alias (and optional Git worktree) using the exact same
    /// containment, policy, and worktree-provisioning rules as <c>ws_*</c> tools.
    /// </summary>
    internal async Task<(bool Ok, string ActiveDir, NodeToolErrorCode ErrorCode, string? Error)> ResolveTargetDirectoryAsync(
        string workspaceKey,
        string rootAlias,
        WsTargetMode mode,
        string? worktreeBranch,
        CancellationToken ct)
    {
        var res = await ResolveWorkspaceTargetAsync(workspaceKey, rootAlias, mode, worktreeBranch, ct).ConfigureAwait(false);
        return (res.Ok, res.ActiveDir, res.ErrorCode, res.Error);
    }

    private async Task<TargetResolution> ResolveWorkspaceTargetAsync(
        string workspaceKey,
        string rootAlias,
        WsTargetMode mode,
        string? worktreeBranch,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspaceKey))
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.InvalidArgs, "WorkspaceKey is required.");

        if (Policy.CloneOnly && mode != WsTargetMode.Clone)
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.PolicyOff, "This node is running in --clone isolation mode; direct and worktree workspace access is refused.");

        if (!Policy.TryResolveWorkspaceRoot(rootAlias, out var canonicalRoot, out var isGitRepo, out var rootErr))
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.PathDenied, rootErr);

        if (Policy.IsPathInProtectedWorkspaceLocation(canonicalRoot))
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.PathDenied, "Workspace root resolves to a protected directory.");

        if (mode == WsTargetMode.Direct)
            return new TargetResolution(true, canonicalRoot, canonicalRoot, isGitRepo, NodeToolErrorCode.None, null);

        if (mode == WsTargetMode.Clone)
            return await ResolveCloneTargetAsync(workspaceKey, rootAlias, canonicalRoot, isGitRepo, worktreeBranch, ct).ConfigureAwait(false);

        // Worktree mode
        if (!Policy.AllowGitWorktrees)
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.PolicyOff, "Git worktree workspaces are disabled by local policy.");

        if (!isGitRepo)
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.InvalidArgs, $"Workspace root alias '{rootAlias}' is not a Git repository.");

        var worktreeBase = NodePolicy.CanonicalizePath(Path.Combine(canonicalRoot, ".meshstead", "worktrees"), Policy.HomeDir);
        var safeSlug = BuildSafeWorktreeSlug(workspaceKey);
        var worktreeDir = Path.Combine(worktreeBase, safeSlug);
        var canonicalWorktreeDir = NodePolicy.CanonicalizePath(worktreeDir, Policy.HomeDir);

        if (!NodePolicy.IsPathStrictlyWithinPrefix(canonicalWorktreeDir, worktreeBase))
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.PathDenied, "Worktree path escapes .meshstead/worktrees/.");

        if (HasGitMarker(canonicalWorktreeDir))
            return new TargetResolution(true, canonicalWorktreeDir, canonicalRoot, true, NodeToolErrorCode.None, null);

        await _worktreeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HasGitMarker(canonicalWorktreeDir))
                return new TargetResolution(true, canonicalWorktreeDir, canonicalRoot, true, NodeToolErrorCode.None, null);

            Directory.CreateDirectory(worktreeBase);
            var branch = SanitizeBranchName(worktreeBranch, workspaceKey);
            var addRes = await RunGitAsync(canonicalRoot, ["worktree", "add", "-B", branch, canonicalWorktreeDir, "HEAD"], ct).ConfigureAwait(false);
            if (addRes.ExitCode != 0)
            {
                // Retry once after pruning stale worktree metadata.
                await RunGitAsync(canonicalRoot, ["worktree", "prune"], ct).ConfigureAwait(false);
                addRes = await RunGitAsync(canonicalRoot, ["worktree", "add", "-B", branch, canonicalWorktreeDir, "HEAD"], ct).ConfigureAwait(false);
                if (addRes.ExitCode != 0)
                    return new TargetResolution(false, "", "", true, NodeToolErrorCode.ProcessFailed, $"git worktree add failed: {Scrub(addRes.Stderr.Trim())}");
            }

            var resolved = NodePolicy.CanonicalizePath(canonicalWorktreeDir, Policy.HomeDir);
            if (!NodePolicy.IsPathStrictlyWithinPrefix(resolved, worktreeBase))
                return new TargetResolution(false, "", "", true, NodeToolErrorCode.PathDenied, "Created worktree path escaped .meshstead/worktrees/.");

            return new TargetResolution(true, resolved, canonicalRoot, true, NodeToolErrorCode.None, null);
        }
        finally
        {
            _worktreeLock.Release();
        }
    }

    private async Task<TargetResolution> ResolveCloneTargetAsync(
        string workspaceKey,
        string rootAlias,
        string canonicalRoot,
        bool isGitRepo,
        string? worktreeBranch,
        CancellationToken ct)
    {
        if (!Policy.AllowGitClones)
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.PolicyOff, "Git clone workspaces are disabled by local policy.");

        if (!isGitRepo)
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.InvalidArgs, $"Workspace root alias '{rootAlias}' is not a Git repository.");

        var cloneBase = NodePolicy.CanonicalizePath(NodeClonePaths.ResolveClonesRootPath(Policy.HomeDir), Policy.HomeDir);
        var slug = NodeClonePaths.BuildCloneSlug(rootAlias, workspaceKey);
        var rawCloneDir = Path.Combine(cloneBase, slug);
        if (IsDirectorySymlink(rawCloneDir))
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.PathDenied, "Clone path cannot be a symbolic link.");

        var canonicalCloneDir = NodePolicy.CanonicalizePath(rawCloneDir, Policy.HomeDir);
        if (!NodePolicy.IsPathStrictlyWithinPrefix(canonicalCloneDir, cloneBase))
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.PathDenied, "Clone path escapes ~/.local/share/meshstead-node/clones/.");

        if (Policy.IsPathInProtectedWorkspaceLocation(canonicalCloneDir))
            return new TargetResolution(false, "", "", false, NodeToolErrorCode.PathDenied, "Clone path resolves to a protected directory.");

        if (HasGitMarker(canonicalCloneDir))
            return new TargetResolution(true, canonicalCloneDir, canonicalRoot, true, NodeToolErrorCode.None, null);

        await _worktreeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HasGitMarker(canonicalCloneDir))
                return new TargetResolution(true, canonicalCloneDir, canonicalRoot, true, NodeToolErrorCode.None, null);

            Directory.CreateDirectory(cloneBase);
            var branch = NodeClonePaths.BuildBranchName(worktreeBranch, workspaceKey);
            var cloneRes = await RunGitAsync(cloneBase, ["clone", "--no-hardlinks", "--local", "--", canonicalRoot, canonicalCloneDir], ct).ConfigureAwait(false);
            if (cloneRes.ExitCode != 0)
                return new TargetResolution(false, "", "", true, NodeToolErrorCode.ProcessFailed, $"git clone failed: {Scrub(cloneRes.Stderr.Trim())}");

            var resolved = NodePolicy.CanonicalizePath(rawCloneDir, Policy.HomeDir);
            if (!NodePolicy.IsPathStrictlyWithinPrefix(resolved, cloneBase) || Policy.IsPathInProtectedWorkspaceLocation(resolved))
                return new TargetResolution(false, "", "", true, NodeToolErrorCode.PathDenied, "Created clone path escaped ~/.local/share/meshstead-node/clones/.");

            var checkoutRes = await RunGitAsync(resolved, ["checkout", "-B", branch], ct).ConfigureAwait(false);
            if (checkoutRes.ExitCode != 0)
                return new TargetResolution(false, "", "", true, NodeToolErrorCode.ProcessFailed, $"git checkout -B failed: {Scrub(checkoutRes.Stderr.Trim())}");

            return new TargetResolution(true, resolved, canonicalRoot, true, NodeToolErrorCode.None, null);
        }
        finally
        {
            _worktreeLock.Release();
        }
    }

    private bool TryResolveContainedPath(
        string activeBase,
        string? rawRelativePath,
        bool allowEmptyAsRoot,
        out string canonicalPath,
        out string? error)
    {
        canonicalPath = "";
        error = null;

        if (rawRelativePath is not null && rawRelativePath.IndexOf('\0') >= 0)
        {
            error = "Path contains invalid NUL character.";
            return false;
        }

        var trimmed = rawRelativePath?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed) || trimmed == ".")
        {
            if (!allowEmptyAsRoot)
            {
                error = "A relative file path is required.";
                return false;
            }
            canonicalPath = activeBase;
        }
        else
        {
            if (trimmed.StartsWith('~') || Path.IsPathRooted(trimmed))
            {
                error = "Only workspace-relative paths are allowed.";
                return false;
            }

            var combined = Path.Combine(activeBase, trimmed);
            try
            {
                canonicalPath = NodePolicy.CanonicalizePath(combined, Policy.HomeDir);
            }
            catch (Exception ex)
            {
                error = $"Path could not be resolved safely: {ex.Message}";
                return false;
            }
        }

        if (!NodePolicy.IsPathWithinPrefix(canonicalPath, activeBase))
        {
            error = "Path escapes the active workspace root (symlink/traversal blocked).";
            return false;
        }

        if (Policy.IsPathInProtectedWorkspaceLocation(canonicalPath))
        {
            error = "Path falls inside a protected credential or meshstead-node configuration directory.";
            return false;
        }

        return true;
    }

    private async Task<(bool Created, string? CommitSha)> TryCreateGitCheckpointAsync(string activeDir, string rawCheckpointId, CancellationToken ct)
    {
        if (!HasGitMarker(activeDir))
            return (false, null);

        var safeId = SanitizeCheckpointId(rawCheckpointId);
        if (safeId.Length == 0)
            return (false, null);

        var refName = "refs/meshstead-checkpoints/" + safeId;
        var existing = await RunGitAsync(activeDir, ["show-ref", "--verify", "--quiet", refName], ct).ConfigureAwait(false);
        if (existing.ExitCode == 0)
        {
            var currentSha = await RunGitAsync(activeDir, ["rev-parse", refName], ct).ConfigureAwait(false);
            return (false, currentSha.ExitCode == 0 ? currentSha.Stdout.Trim() : null);
        }

        var stash = await RunGitAsync(activeDir, ["stash", "create"], ct).ConfigureAwait(false);
        var sha = stash.ExitCode == 0 ? stash.Stdout.Trim() : "";
        if (string.IsNullOrEmpty(sha))
        {
            var head = await RunGitAsync(activeDir, ["rev-parse", "HEAD"], ct).ConfigureAwait(false);
            if (head.ExitCode != 0)
                return (false, null);
            sha = head.Stdout.Trim();
        }

        if (string.IsNullOrEmpty(sha))
            return (false, null);

        var update = await RunGitAsync(activeDir, ["update-ref", refName, sha], ct).ConfigureAwait(false);
        return update.ExitCode == 0 ? (true, sha) : (false, null);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunGitAsync(string workDir, string[] gitArgs, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment.Clear();
        foreach (var (k, v) in BuildWorkspaceEnvironment())
            psi.Environment[k] = v;

        foreach (var a in gitArgs)
            psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            return (-1, "", "Failed to start git.");

        try { proc.StandardInput.Close(); } catch { }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(GitTimeoutSeconds));

        var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return (-1, "", "git command timed out.");
        }
    }

    private Dictionary<string, string> BuildWorkspaceEnvironment() =>
        NodeEnvironmentFilter.BuildFromCurrentProcessForPosture(
            Policy.WorkspacePosture,
            Policy.AllowSshAuthSock,
            Policy.AllowedEnv);

    // ---- Formatting & utility helpers ----

    private string Scrub(string text) => NodeSecretScrubber.Scrub(text, _ownToken);

    private static bool HasGitMarker(string dir) =>
        Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"));

    private static bool IsDirectorySymlink(string path)
    {
        try
        {
            return new DirectoryInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildSafeWorktreeSlug(string workspaceKey)
    {
        var sb = new StringBuilder(Math.Min(workspaceKey.Length, 48));
        foreach (var ch in workspaceKey)
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_')
                sb.Append(ch);
            else
                sb.Append('_');
        }
        var stem = sb.ToString().Trim('_');
        if (stem.Length > 40) stem = stem[..40];
        if (stem.Length == 0) stem = "ws";
        var hash = ShortHashHex(workspaceKey);
        return $"{stem}-{hash}";
    }

    private static string SanitizeBranchName(string? rawBranch, string workspaceKey) =>
        NodeClonePaths.BuildBranchName(rawBranch, workspaceKey);

    private static string SanitizeCheckpointId(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_' or '.')
                sb.Append(ch);
        }
        var candidate = sb.ToString().Trim('.', '-');
        while (candidate.Contains("..", StringComparison.Ordinal))
            candidate = candidate.Replace("..", ".", StringComparison.Ordinal);
        return candidate.Length > 80 ? candidate[..80] : candidate;
    }

    private static string ShortHashHex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash.AsSpan(0, 4));
    }

    private static string ToRelativeSlashPath(string activeBase, string fullPath)
    {
        var rel = Path.GetRelativePath(activeBase, fullPath);
        return rel.Replace('\\', '/');
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    private static Regex CompileSimpleGlob(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                sb.Append(".*");
                i++;
                if (i + 1 < glob.Length && glob[i + 1] == '/')
                    i++;
            }
            else if (c == '*')
            {
                sb.Append("[^/]*");
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    }

    private static (string Text, bool Truncated) TruncateUtf8(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text) || maxBytes <= 0)
            return ("", !string.IsNullOrEmpty(text));

        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return (text, false);

        var totalBytes = 0;
        var charIndex = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (totalBytes + runeBytes > maxBytes)
                break;
            totalBytes += runeBytes;
            charIndex += rune.Utf16SequenceLength;
        }

        return (text[..charIndex], true);
    }

    private static (string Stdout, string Stderr, bool Cut) TruncateCombinedUtf8(string stdout, string stderr, int maxTotalBytes)
    {
        var outBytes = Encoding.UTF8.GetByteCount(stdout);
        var errBytes = Encoding.UTF8.GetByteCount(stderr);
        if (outBytes + errBytes <= maxTotalBytes)
            return (stdout, stderr, false);

        var errBudget = Math.Min(errBytes, maxTotalBytes / 4);
        var outBudget = Math.Min(outBytes, maxTotalBytes - errBudget);
        if (outBudget + errBudget < maxTotalBytes && errBytes > errBudget)
            errBudget = Math.Min(errBytes, maxTotalBytes - outBudget);

        var (cutOut, _) = TruncateUtf8(stdout, outBudget);
        var (cutErr, _) = TruncateUtf8(stderr, errBudget);
        return (cutOut, cutErr, true);
    }

    private static bool TryDeserialize<T>(string? json, JsonTypeInfo<T> typeInfo, out T? value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            value = JsonSerializer.Deserialize(json, typeInfo);
            return value is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static NodeToolResponse OkJson<T>(string callKey, T payload, JsonTypeInfo<T> typeInfo, bool truncated = false) =>
        new(callKey, Ok: true, Content: JsonSerializer.Serialize(payload, typeInfo), Truncated: truncated);

    private static NodeToolResponse Error(string callKey, NodeToolErrorCode code, string message) =>
        new(callKey, Ok: false, Content: "", ErrorCode: code, ErrorMessage: message);

    private static string? FindExecutableOnPath(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        var exeName = OperatingSystem.IsWindows() ? name + ".exe" : name;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static async Task<byte[]> DrainPipeAsync(Stream stream, OutputBudget budget)
    {
        var captured = new MemoryStream();
        var chunk = new byte[8192];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(chunk).ConfigureAwait(false);
                if (read == 0) break;
                var take = budget.Reserve(read);
                if (take > 0)
                    captured.Write(chunk, 0, take);
            }
        }
        catch { }
        return captured.ToArray();
    }

    private sealed class OutputBudget(int maxBytes)
    {
        private int _remaining = maxBytes;
        private int _truncated;
        public bool Truncated => Volatile.Read(ref _truncated) != 0;

        public int Reserve(int requested)
        {
            while (true)
            {
                var current = Volatile.Read(ref _remaining);
                if (current <= 0)
                {
                    Volatile.Write(ref _truncated, 1);
                    return 0;
                }
                var take = Math.Min(current, requested);
                if (Interlocked.CompareExchange(ref _remaining, current - take, current) == current)
                {
                    if (take < requested)
                        Volatile.Write(ref _truncated, 1);
                    return take;
                }
            }
        }
    }

    private sealed class ByteRingBuffer(int capacity)
    {
        private readonly byte[] _buf = new byte[capacity];
        private readonly Lock _lock = new();
        private int _head;
        private int _count;
        private bool _overflowed;

        public void Append(ReadOnlySpan<byte> data)
        {
            lock (_lock)
            {
                if (data.Length >= _buf.Length)
                {
                    data[^_buf.Length..].CopyTo(_buf);
                    _head = 0;
                    _count = _buf.Length;
                    _overflowed = true;
                    return;
                }

                for (var i = 0; i < data.Length; i++)
                {
                    var writeIdx = (_head + _count) % _buf.Length;
                    if (_count == _buf.Length)
                    {
                        _buf[_head] = data[i];
                        _head = (_head + 1) % _buf.Length;
                        _overflowed = true;
                    }
                    else
                    {
                        _buf[writeIdx] = data[i];
                        _count++;
                    }
                }
            }
        }

        public (string Text, bool Truncated) ReadTailLines(int maxLines)
        {
            byte[] copy;
            bool overflowed;
            lock (_lock)
            {
                overflowed = _overflowed;
                copy = new byte[_count];
                var firstLen = Math.Min(_count, _buf.Length - _head);
                Array.Copy(_buf, _head, copy, 0, firstLen);
                if (firstLen < _count)
                    Array.Copy(_buf, 0, copy, firstLen, _count - firstLen);
            }

            if (copy.Length == 0)
                return ("", overflowed);

            var full = Encoding.UTF8.GetString(copy);
            if (maxLines <= 0)
                return (full, overflowed);

            var lineCount = 0;
            var startIdx = 0;
            var trimmed = false;
            for (var i = full.Length - 1; i >= 0; i--)
            {
                if (full[i] == '\n')
                {
                    lineCount++;
                    if (lineCount == maxLines + 1)
                    {
                        startIdx = i + 1;
                        trimmed = true;
                        break;
                    }
                }
            }

            return (trimmed ? full[startIdx..] : full, overflowed || trimmed);
        }
    }

    private sealed class TrackedProcess(
        string processId,
        string workspaceKey,
        string command,
        string workingDirectory,
        NodeProcessGroup group,
        DateTimeOffset startedAt,
        TimeProvider clock) : IDisposable
    {
        private readonly ByteRingBuffer _stdout = new(NodeLimits.WorkspaceProcessRingBufferBytes);
        private readonly ByteRingBuffer _stderr = new(NodeLimits.WorkspaceProcessRingBufferBytes);
        private readonly SemaphoreSlim _stdinLock = new(1, 1);
        private int _killed;
        private int _exited;
        private int? _exitCode;
        private DateTimeOffset? _exitedAt;
        private bool _stdinClosed;

        public string ProcessId => processId;
        public string WorkspaceKey => workspaceKey;
        public DateTimeOffset StartedAt => startedAt;
        public DateTimeOffset? ExitedAt => _exitedAt;
        public bool IsRunning => Volatile.Read(ref _exited) == 0;

        public void StartMonitoring()
        {
            _ = DrainToRingAsync(group.Process.StandardOutput.BaseStream, _stdout);
            _ = DrainToRingAsync(group.Process.StandardError.BaseStream, _stderr);
            _ = Task.Run(async () =>
            {
                try
                {
                    await group.Process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    _exitCode = group.Process.ExitCode;
                }
                catch { }
                finally
                {
                    _exitedAt = clock.GetUtcNow();
                    Volatile.Write(ref _exited, 1);
                }
            }, CancellationToken.None);
        }

        public WsProcessInfoReply ToInfo()
        {
            var exited = Volatile.Read(ref _exited) != 0;
            var killed = Volatile.Read(ref _killed) != 0;
            var status = !exited ? "running" : killed ? "killed" : "exited";
            return new WsProcessInfoReply(processId, command, workingDirectory, status, _exitCode, startedAt, _exitedAt);
        }

        public (string Text, bool Truncated) ReadStdout(int tailLines) => _stdout.ReadTailLines(tailLines);
        public (string Text, bool Truncated) ReadStderr(int tailLines) => _stderr.ReadTailLines(tailLines);

        public async Task<bool> SendInputAsync(string data, bool closeStdin, CancellationToken ct)
        {
            if (!IsRunning || _stdinClosed) return false;
            await _stdinLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!IsRunning || _stdinClosed) return false;
                if (data.Length > 0)
                {
                    var bytes = Encoding.UTF8.GetBytes(data);
                    await group.Process.StandardInput.BaseStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await group.Process.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
                }
                if (closeStdin)
                {
                    _stdinClosed = true;
                    group.Process.StandardInput.Close();
                }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _stdinLock.Release();
            }
        }

        public bool Stop()
        {
            if (Volatile.Read(ref _exited) != 0)
                return false;
            if (Interlocked.Exchange(ref _killed, 1) != 0)
                return false;
            group.Kill();
            try
            {
                group.Process.WaitForExit(3000);
                _exitCode = group.Process.HasExited ? group.Process.ExitCode : null;
            }
            catch { }
            _exitedAt ??= clock.GetUtcNow();
            Volatile.Write(ref _exited, 1);
            return true;
        }

        public void Dispose()
        {
            group.Dispose();
            _stdinLock.Dispose();
        }

        private static async Task DrainToRingAsync(Stream stream, ByteRingBuffer ring)
        {
            var buf = new byte[8192];
            try
            {
                while (true)
                {
                    var n = await stream.ReadAsync(buf).ConfigureAwait(false);
                    if (n == 0) break;
                    ring.Append(buf.AsSpan(0, n));
                }
            }
            catch { }
        }
    }
}
