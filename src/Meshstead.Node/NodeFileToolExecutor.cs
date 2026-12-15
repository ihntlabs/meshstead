using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Executes paired-device tools (<c>device_status</c>, <c>device_list_files</c>, <c>device_read_file</c>,
/// <c>device_edit_file</c>, <c>device_write_file</c>, <c>device_exec</c>, <c>device_screenshot</c>, <c>device_cua</c>)
/// locally on the user's machine under the immutable <see cref="NodePolicy"/>, <see cref="SafeFileOpener"/>
/// (<c>O_NOFOLLOW</c>), <see cref="NodeExecRunner"/>, <see cref="NodeScreenshotRunner"/>, <see cref="NodeCuaRunner"/>,
/// <see cref="ILocalApprovalBroker"/>, and <see cref="NodeSecretScrubber"/>.
/// </summary>
public sealed class NodeFileToolExecutor
{
    private readonly NodePolicyHolder _policyHolder;
    private NodePolicy policy => _policyHolder.Current;
    private readonly ILocalApprovalBroker approvals;
    private readonly string deviceName;
    private readonly string? ownToken;
    private readonly Action<NodeApprovalPrompt>? onLocalPrompt;
    private readonly NodeExecRunner _execRunner;
    private readonly NodeScreenshotRunner _screenshotRunner;
    private readonly NodeCuaLeaseManager _cuaLeaseManager;
    private readonly NodeCuaRunner _cuaRunner;
    private readonly NodeMcpLeaseManager _mcpLeaseManager;
    private readonly NodeMcpManager _mcpManager;
    private readonly NodeMcpRunner _mcpRunner;

    public NodeFileToolExecutor(
        NodePolicy policy,
        ILocalApprovalBroker approvals,
        string deviceName,
        string? ownToken = null,
        Action<NodeApprovalPrompt>? onLocalPrompt = null,
        ScreenshotCaptureHandler? screenshotCapture = null,
        NodeCuaLeaseManager? cuaLeaseManager = null,
        CuaDriverMcpClient? cuaDriver = null,
        NodeCuaRunner? cuaRunner = null,
        NodeMcpLeaseManager? mcpLeaseManager = null,
        NodeMcpManager? mcpManager = null,
        NodeMcpRunner? mcpRunner = null)
        : this(
            new NodePolicyHolder(policy),
            approvals,
            deviceName,
            ownToken,
            onLocalPrompt,
            screenshotCapture,
            cuaLeaseManager,
            cuaDriver,
            cuaRunner,
            mcpLeaseManager,
            mcpManager,
            mcpRunner) { }

    public NodeFileToolExecutor(
        NodePolicyHolder policyHolder,
        ILocalApprovalBroker approvals,
        string deviceName,
        string? ownToken = null,
        Action<NodeApprovalPrompt>? onLocalPrompt = null,
        ScreenshotCaptureHandler? screenshotCapture = null,
        NodeCuaLeaseManager? cuaLeaseManager = null,
        CuaDriverMcpClient? cuaDriver = null,
        NodeCuaRunner? cuaRunner = null,
        NodeMcpLeaseManager? mcpLeaseManager = null,
        NodeMcpManager? mcpManager = null,
        NodeMcpRunner? mcpRunner = null)
    {
        _policyHolder = policyHolder ?? throw new ArgumentNullException(nameof(policyHolder));
        this.approvals = approvals;
        this.deviceName = deviceName;
        this.ownToken = ownToken;
        this.onLocalPrompt = onLocalPrompt;
        _execRunner = new NodeExecRunner(policyHolder, approvals, ownToken, onLocalPrompt);
        _screenshotRunner = new NodeScreenshotRunner(policyHolder, approvals, ownToken, onLocalPrompt, screenshotCapture);
        _cuaLeaseManager = cuaLeaseManager ?? new NodeCuaLeaseManager();
        _cuaRunner = cuaRunner ?? new NodeCuaRunner(
            policyHolder,
            approvals,
            _cuaLeaseManager,
            cuaDriver ?? new CuaDriverMcpClient(policyHolder),
            ownToken,
            onLocalPrompt);
        _mcpLeaseManager = mcpLeaseManager ?? new NodeMcpLeaseManager();
        _mcpManager = mcpManager ?? new NodeMcpManager(policyHolder, ownToken: ownToken);
        _mcpRunner = mcpRunner ?? new NodeMcpRunner(
            approvals,
            _mcpLeaseManager,
            _mcpManager,
            ownToken,
            onLocalPrompt);
    }

    public NodeCuaLeaseManager CuaLeaseManager => _cuaLeaseManager;
    public NodeMcpLeaseManager McpLeaseManager => _mcpLeaseManager;
    public NodeMcpManager McpManager => _mcpManager;

    public async Task<NodeToolResponse> ExecuteAsync(
        NodeToolRequest request,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        try
        {
            var response = request.Tool switch
            {
                NodeToolNames.Status => ExecuteStatus(request.CallKey),
                NodeToolNames.ListFiles => await ExecuteListFilesAsync(request, onStatus, ct).ConfigureAwait(false),
                NodeToolNames.ReadFile => await ExecuteReadFileAsync(request, onStatus, ct).ConfigureAwait(false),
                NodeToolNames.EditFile => await ExecuteEditFileAsync(request, onStatus, ct).ConfigureAwait(false),
                NodeToolNames.WriteFile => await ExecuteWriteFileAsync(request, onStatus, ct).ConfigureAwait(false),
                NodeToolNames.Exec => await _execRunner.ExecuteAsync(request, onStatus, ct).ConfigureAwait(false),
                NodeToolNames.Screenshot => await _screenshotRunner.ExecuteAsync(request, onStatus, ct).ConfigureAwait(false),
                NodeToolNames.Cua => await _cuaRunner.ExecuteAsync(request, onStatus, ct).ConfigureAwait(false),
                _ when NodeToolNames.IsLocalMcpTool(request.Tool) => await _mcpRunner.ExecuteAsync(request, onStatus, ct).ConfigureAwait(false),
                _ => new NodeToolResponse(
                    request.CallKey,
                    Ok: false,
                    Content: "",
                    ErrorCode: NodeToolErrorCode.InvalidArgs,
                    ErrorMessage: $"Unsupported device tool '{request.Tool}'."),
            };

            return response with
            {
                Content = NodeSecretScrubber.Scrub(response.Content, ownToken),
                ErrorMessage = response.ErrorMessage is null ? null : NodeSecretScrubber.Scrub(response.ErrorMessage, ownToken),
            };
        }
        catch (OperationCanceledException)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.Cancelled,
                ErrorMessage: "Device tool execution was cancelled.");
        }
        catch (UnauthorizedAccessException ex)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.PathDenied,
                ErrorMessage: NodeSecretScrubber.Scrub(ex.Message, ownToken));
        }
        catch (FileNotFoundException)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.NotFound,
                ErrorMessage: "The requested file was not found.");
        }
        catch (Exception ex)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InternalError,
                ErrorMessage: NodeSecretScrubber.Scrub($"Device tool failed: {ex.Message}", ownToken));
        }
    }

    private NodeToolResponse ExecuteStatus(string callKey)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Device: {deviceName}");
        sb.AppendLine($"Version: {SignalRNodeClient.ClientVersion}");
        sb.AppendLine($"Hostname: {Environment.MachineName}");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription}");
        sb.AppendLine($"Arch: {RuntimeInformation.OSArchitecture}");
        sb.AppendLine($"Files policy: {policy.FilesPosture}");
        sb.AppendLine($"Shell policy: {policy.ShellPosture}");
        sb.AppendLine($"Screen policy: {policy.ScreenPosture}");
        var cuaHint = policy.CuaPosture != NodeCuaPosture.Off
            ? " (use device_cua list_windows/capture to inspect & control desktop windows independently of Screen policy)"
            : "";
        sb.AppendLine($"CUA policy: {policy.CuaPosture}{cuaHint}");
        if (_cuaLeaseManager.TryGetActive(out var leaseExpiresAt))
            sb.AppendLine($"CUA lease: active until {leaseExpiresAt:O}");
        var advertisedMcp = _mcpManager.GetAdvertisedServers();
        if (advertisedMcp.Count > 0)
        {
            var mcpLeases = _mcpLeaseManager.GetActiveExpiries();
            sb.AppendLine($"Local MCP servers ({advertisedMcp.Count}):");
            foreach (var srv in advertisedMcp)
            {
                var health = srv.Healthy ? "healthy" : $"error: {srv.Error ?? "unhealthy"}";
                var leaseNote = mcpLeases.TryGetValue(srv.Slug, out var exp) ? $", lease until {exp:O}" : "";
                sb.AppendLine($"  - {srv.Name} ({srv.Slug}): {srv.Posture}, {srv.Tools?.Count ?? 0} tool(s), {health}{leaseNote}");
            }
        }
        if (policy.AllowedRoots.Count > 0)
        {
            sb.AppendLine($"Allowed roots ({policy.AllowedRoots.Count}):");
            foreach (var root in policy.AllowedRoots)
                sb.AppendLine($"  - {root}");
        }
        else
        {
            sb.AppendLine("Allowed roots: (none configured)");
        }
        return new NodeToolResponse(callKey, Ok: true, Content: sb.ToString().TrimEnd());
    }

    private async Task<NodeToolResponse> ExecuteListFilesAsync(
        NodeToolRequest request,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        var args = ParseArgs(request.ArgumentsJson, NodeProtocolJsonContext.Default.DeviceListFilesArgs)
            ?? new DeviceListFilesArgs();

        var eval = policy.EvaluateFile(args.Path, NodeFileOp.List);
        if (await AuthorizeAsync(request, eval, $"List files in {eval.CanonicalPath ?? args.Path}", null, onStatus, ct).ConfigureAwait(false) is { } denied)
            return denied;

        var targetDir = eval.CanonicalPath!;
        if (!Directory.Exists(targetDir))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.NotFound,
                ErrorMessage: $"Directory not found: {args.Path ?? targetDir}");
        }

        var maxEntries = Math.Clamp(args.MaxEntries ?? 200, 1, NodeLimits.MaxListEntries);
        var entries = new List<string>();
        var truncated = false;

        void Walk(string dir, string prefix)
        {
            IEnumerable<string> items;
            try
            {
                items = Directory.EnumerateFileSystemEntries(dir).OrderBy(p => p, StringComparer.Ordinal);
            }
            catch
            {
                return;
            }

            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                if (entries.Count >= maxEntries)
                {
                    truncated = true;
                    return;
                }

                // Never surface denied sensitive files/directories or follow symlinks pointing outside policy.
                var itemEval = policy.EvaluateFile(item, NodeFileOp.List);
                if (itemEval.Decision == PolicyDecision.Deny)
                    continue;

                var name = Path.GetFileName(item);
                var rel = string.IsNullOrEmpty(prefix) ? name : $"{prefix}/{name}";
                var isDir = Directory.Exists(item);
                var isLink = new FileInfo(item).LinkTarget is not null || new DirectoryInfo(item).LinkTarget is not null;

                if (isDir)
                {
                    entries.Add(isLink ? $"{rel}/ -> [symlink]" : $"{rel}/");
                    if (args.Recursive && !isLink && entries.Count < maxEntries)
                        Walk(item, rel);
                }
                else
                {
                    long size = 0;
                    try { size = new FileInfo(item).Length; } catch { }
                    entries.Add(string.Create(CultureInfo.InvariantCulture, $"{rel} ({size} bytes)"));
                }
            }
        }

        Walk(targetDir, "");

        var sb = new StringBuilder();
        sb.AppendLine($"Directory: {targetDir}");
        if (entries.Count == 0)
        {
            sb.AppendLine("(empty)");
        }
        else
        {
            foreach (var entry in entries)
                sb.AppendLine(entry);
            if (truncated)
                sb.AppendLine($"... truncated at {maxEntries} entries.");
        }

        return new NodeToolResponse(request.CallKey, Ok: true, Content: sb.ToString().TrimEnd(), Truncated: truncated);
    }

    private async Task<NodeToolResponse> ExecuteReadFileAsync(
        NodeToolRequest request,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        var args = ParseArgs(request.ArgumentsJson, NodeProtocolJsonContext.Default.DeviceReadFileArgs);
        if (args is null || string.IsNullOrWhiteSpace(args.Path))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: "Give the file path in \"path\".");
        }

        var eval = policy.EvaluateFile(args.Path, NodeFileOp.Read);
        if (await AuthorizeAsync(request, eval, $"Read file {eval.CanonicalPath ?? args.Path}", null, onStatus, ct).ConfigureAwait(false) is { } denied)
            return denied;

        if (VerifyNotSwapped(args.Path, eval, NodeFileOp.Read, request.CallKey) is { } swapped)
            return swapped;

        var canonical = eval.CanonicalPath!;
        if (Directory.Exists(canonical))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.IsDirectory,
                ErrorMessage: $"'{args.Path}' is a directory; use device_list_files instead.");
        }

        byte[] buffer;
        long totalSize;
        var byteTruncated = false;

        await using (var fs = SafeFileOpener.OpenReadNoFollow(canonical))
        {
            totalSize = fs.Length;
            var toRead = (int)Math.Min(totalSize, NodeLimits.MaxFileReadBytes);
            byteTruncated = totalSize > NodeLimits.MaxFileReadBytes;
            buffer = new byte[toRead];
            var read = 0;
            while (read < toRead)
            {
                var n = await fs.ReadAsync(buffer.AsMemory(read, toRead - read), ct).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }
            if (read != toRead)
                buffer = buffer[..read];
        }

        // Binary detection: NUL byte in first 8 KB.
        var checkLen = Math.Min(buffer.Length, 8192);
        if (Array.IndexOf(buffer, (byte)0, 0, checkLen) >= 0)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.BinaryFile,
                ErrorMessage: string.Create(CultureInfo.InvariantCulture, $"{args.Path} is not a UTF-8 text file ({totalSize} bytes)."));
        }

        var text = Encoding.UTF8.GetString(buffer);
        var lines = text.Split('\n');
        if (byteTruncated && lines.Length > 1)
            lines = lines[..^1]; // drop potentially cut trailing partial line

        var startLine = Math.Max(1, args.StartLine ?? 1);
        var maxLines = Math.Clamp(args.MaxLines ?? NodeLimits.DefaultLinesPerPage, 1, NodeLimits.MaxLinesPerPage);

        if (startLine > lines.Length && lines.Length > 0 && !(lines.Length == 1 && lines[0].Length == 0))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: string.Create(CultureInfo.InvariantCulture, $"start_line {startLine} is past the end of the file ({lines.Length} lines)."));
        }

        var sliceStart = Math.Min(startLine - 1, lines.Length);
        var count = Math.Min(maxLines, lines.Length - sliceStart);
        var pageLines = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            var line = lines[sliceStart + i].TrimEnd('\r');
            pageLines.AppendLine(line);
        }

        var endLine = sliceStart + count;
        var pageTruncated = endLine < lines.Length || byteTruncated;
        if (pageTruncated)
        {
            pageLines.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[Showing lines {startLine}-{endLine} of {lines.Length}{(byteTruncated ? "+" : "")} (file size {totalSize} bytes). Use start_line to read more.]"));
        }

        return new NodeToolResponse(request.CallKey, Ok: true, Content: pageLines.ToString().TrimEnd(), Truncated: pageTruncated);
    }

    private async Task<NodeToolResponse> ExecuteEditFileAsync(
        NodeToolRequest request,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        var args = ParseArgs(request.ArgumentsJson, NodeProtocolJsonContext.Default.DeviceEditFileArgs);
        if (args is null || string.IsNullOrWhiteSpace(args.Path) || string.IsNullOrEmpty(args.OldText) || args.NewText is null)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: "Provide \"path\", non-empty \"old_text\", and \"new_text\".");
        }

        if (string.Equals(args.OldText, args.NewText, StringComparison.Ordinal))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: "\"new_text\" is identical to \"old_text\"; nothing to change.");
        }

        if (NodeSecretScrubber.ContainsRedactionMarker(args.OldText) || NodeSecretScrubber.ContainsRedactionMarker(args.NewText))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: NodeSecretScrubber.MaskedContent);
        }

        if (Encoding.UTF8.GetByteCount(args.OldText) > NodeLimits.MaxFileWriteBytes
            || Encoding.UTF8.GetByteCount(args.NewText) > NodeLimits.MaxFileWriteBytes)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.TooLarge,
                ErrorMessage: $"Edit payload exceeds {NodeLimits.MaxFileWriteBytes} bytes.");
        }

        var eval = policy.EvaluateFile(args.Path, NodeFileOp.Write);
        var detail = $"--- old_text\n{TruncatePreview(args.OldText)}\n+++ new_text\n{TruncatePreview(args.NewText)}";
        if (await AuthorizeAsync(request, eval, $"Edit file {eval.CanonicalPath ?? args.Path}", detail, onStatus, ct).ConfigureAwait(false) is { } denied)
            return denied;

        if (VerifyNotSwapped(args.Path, eval, NodeFileOp.Write, request.CallKey) is { } swappedBeforeRead)
            return swappedBeforeRead;

        var canonical = eval.CanonicalPath!;
        string existing;
        await using (var readFs = SafeFileOpener.OpenReadNoFollow(canonical))
        {
            if (readFs.Length > NodeLimits.MaxFileWriteBytes * 4)
            {
                return new NodeToolResponse(
                    request.CallKey,
                    Ok: false,
                    Content: "",
                    ErrorCode: NodeToolErrorCode.TooLarge,
                    ErrorMessage: "Target file is too large to edit safely.");
            }

            using var reader = new StreamReader(readFs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            existing = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }

        var occurrences = CountOccurrences(existing, args.OldText, out var firstIndex);
        if (occurrences == 0)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.NoMatch,
                ErrorMessage: $"Could not find exact \"old_text\" in {args.Path}.");
        }

        if (occurrences > 1 && !args.ReplaceAll)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.AmbiguousMatch,
                ErrorMessage: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Found {occurrences} matches for \"old_text\" in {args.Path}. Provide more surrounding context or set replace_all: true."));
        }

        var firstLine = CountLinesBefore(existing, firstIndex);
        var updated = args.ReplaceAll
            ? existing.Replace(args.OldText, args.NewText, StringComparison.Ordinal)
            : string.Concat(existing.AsSpan(0, firstIndex), args.NewText, existing.AsSpan(firstIndex + args.OldText.Length));

        // Re-evaluate both raw path and canonical path right before write to catch intermediate symlink swaps.
        if (VerifyNotSwapped(args.Path, eval, NodeFileOp.Write, request.CallKey) is { } swappedBeforeWrite)
            return swappedBeforeWrite;

        var updatedBytes = Encoding.UTF8.GetBytes(updated);
        await using (var writeFs = SafeFileOpener.OpenWriteNoFollow(canonical, truncate: true))
        {
            await writeFs.WriteAsync(updatedBytes, ct).ConfigureAwait(false);
            await writeFs.FlushAsync(ct).ConfigureAwait(false);
        }

        var replaced = args.ReplaceAll ? occurrences : 1;
        var summary = replaced == 1
            ? string.Create(CultureInfo.InvariantCulture, $"Edited {canonical} (1 replacement at line {firstLine}).")
            : string.Create(CultureInfo.InvariantCulture, $"Edited {canonical} ({replaced} replacements starting at line {firstLine}).");
        return new NodeToolResponse(request.CallKey, Ok: true, Content: summary);
    }

    private async Task<NodeToolResponse> ExecuteWriteFileAsync(
        NodeToolRequest request,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        var args = ParseArgs(request.ArgumentsJson, NodeProtocolJsonContext.Default.DeviceWriteFileArgs);
        if (args is null || string.IsNullOrWhiteSpace(args.Path) || args.Content is null)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: "Provide \"path\" and \"content\".");
        }

        if (NodeSecretScrubber.ContainsRedactionMarker(args.Content))
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.InvalidArgs,
                ErrorMessage: NodeSecretScrubber.MaskedContent);
        }

        var bytes = Encoding.UTF8.GetBytes(args.Content);
        if (bytes.Length > NodeLimits.MaxFileWriteBytes)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.TooLarge,
                ErrorMessage: string.Create(CultureInfo.InvariantCulture, $"Content exceeds {NodeLimits.MaxFileWriteBytes} bytes."));
        }

        var eval = policy.EvaluateFile(args.Path, NodeFileOp.Write);
        var detail = string.Create(CultureInfo.InvariantCulture, $"Write {bytes.Length} bytes:\n{TruncatePreview(args.Content)}");
        if (await AuthorizeAsync(request, eval, $"Write file {eval.CanonicalPath ?? args.Path}", detail, onStatus, ct).ConfigureAwait(false) is { } denied)
            return denied;

        if (VerifyNotSwapped(args.Path, eval, NodeFileOp.Write, request.CallKey) is { } swappedBeforeCreate)
            return swappedBeforeCreate;

        var canonical = eval.CanonicalPath!;
        var parentDir = Path.GetDirectoryName(canonical);
        if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
        {
            if (!args.CreateDirectories)
            {
                return new NodeToolResponse(
                    request.CallKey,
                    Ok: false,
                    Content: "",
                    ErrorCode: NodeToolErrorCode.NotFound,
                    ErrorMessage: $"Parent directory does not exist for '{args.Path}'. Set create_directories: true to create it.");
            }
            Directory.CreateDirectory(parentDir);
        }

        // Re-verify raw path and canonical path after directory creation to guard against TOCTOU / symlink swaps.
        if (VerifyNotSwapped(args.Path, eval, NodeFileOp.Write, request.CallKey) is { } swappedBeforeWrite)
            return swappedBeforeWrite;

        await using (var writeFs = SafeFileOpener.OpenWriteNoFollow(canonical, truncate: true))
        {
            await writeFs.WriteAsync(bytes, ct).ConfigureAwait(false);
            await writeFs.FlushAsync(ct).ConfigureAwait(false);
        }

        return new NodeToolResponse(
            request.CallKey,
            Ok: true,
            Content: string.Create(CultureInfo.InvariantCulture, $"Wrote {canonical} ({bytes.Length} bytes)."));
    }

    private async Task<NodeToolResponse?> AuthorizeAsync(
        NodeToolRequest request,
        PolicyEvaluation eval,
        string summary,
        string? detail,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        if (eval.Decision == PolicyDecision.Deny)
        {
            var code = policy.FilesPosture == NodeFilesPosture.Off
                ? NodeToolErrorCode.PolicyOff
                : NodeToolErrorCode.PathDenied;
            return new NodeToolResponse(request.CallKey, Ok: false, Content: "", ErrorCode: code, ErrorMessage: eval.Reason);
        }

        if (eval.Decision == PolicyDecision.Allow)
            return null;

        var approvalTimeout = TimeSpan.FromSeconds(policy.ApprovalTimeoutSeconds);
        var decision = await approvals.RequestApprovalAsync(
            request.CallKey,
            request.Tool,
            summary,
            eval.CanonicalPath,
            detail,
            request.AgentName,
            approvalTimeout,
            async prompt =>
            {
                onLocalPrompt?.Invoke(prompt);
                if (onStatus is not null)
                    await onStatus(new NodeToolStatusUpdate(request.CallKey, "awaiting_approval", summary, prompt.ApprovalId)).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        if (decision != NodeApprovalDecision.AllowOnce)
        {
            return new NodeToolResponse(
                request.CallKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.ApprovalDenied,
                ErrorMessage: "The action was denied or timed out on the local device.");
        }

        if (onStatus is not null)
            await onStatus(new NodeToolStatusUpdate(request.CallKey, "running", summary)).ConfigureAwait(false);

        return null;
    }

    private NodeToolResponse? VerifyNotSwapped(string rawPath, PolicyEvaluation authorizedEval, NodeFileOp op, string callKey)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var reEval = policy.EvaluateFile(rawPath, op);
        if (reEval.Decision == PolicyDecision.Deny
            || reEval.CanonicalPath is null
            || authorizedEval.CanonicalPath is null
            || !string.Equals(reEval.CanonicalPath, authorizedEval.CanonicalPath, comparison)
            || (authorizedEval.Decision == PolicyDecision.Allow && reEval.Decision != PolicyDecision.Allow))
        {
            return new NodeToolResponse(
                callKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.PathDenied,
                ErrorMessage: "Target path changed or escaped local policy between authorization and file open (TOCTOU guard).");
        }

        // Also confirm the previously resolved canonical path still has no symlinked ancestor pointing elsewhere.
        var reCanonical = NodePolicy.CanonicalizePath(authorizedEval.CanonicalPath);
        if (!string.Equals(reCanonical, authorizedEval.CanonicalPath, comparison))
        {
            return new NodeToolResponse(
                callKey,
                Ok: false,
                Content: "",
                ErrorCode: NodeToolErrorCode.PathDenied,
                ErrorMessage: "Target ancestor directory became a symlink after authorization (TOCTOU guard).");
        }

        return null;
    }

    private static T? ParseArgs<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static int CountOccurrences(string haystack, string needle, out int firstIndex)
    {
        firstIndex = haystack.IndexOf(needle, StringComparison.Ordinal);
        if (firstIndex < 0) return 0;
        var count = 1;
        var pos = firstIndex + needle.Length;
        while ((pos = haystack.IndexOf(needle, pos, StringComparison.Ordinal)) >= 0)
        {
            count++;
            pos += needle.Length;
        }
        return count;
    }

    private static int CountLinesBefore(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
            if (text[i] == '\n') line++;
        return line;
    }

    private static string TruncatePreview(string text)
    {
        const int max = 600;
        return text.Length <= max ? text : text[..max] + "\n... [truncated]";
    }
}
