using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;

namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Agentless OpenSSH implementation of <see cref="ISshWorkspaceSandboxClient"/>.
/// Every command resolves and checks the target IP via <see cref="ISshHostProber"/>, spins up an ephemeral
/// zero-disk <see cref="LocalSshAgentSocket"/>, dials the verified IP directly with <c>--</c>, enforces
/// strict host-key pinning, and disposes/zeroes all key material before returning.
/// </summary>
public sealed partial class SshSandboxClient(
    ISshHostProber prober,
    Func<SshWorkspaceTarget, CancellationToken, Task<string?>> privateKeyOpener,
    TimeProvider? time = null) : ISshWorkspaceSandboxClient
{
    public const string SecretInjectionRefusal =
        "Vault secret injection is not supported on SSH remote workspaces. Use credentials on the remote host or switch this room to Managed Sandbox.";

    public const string RestoreRefusal =
        "Snapshot undo/restore is not supported on SSH remote workspaces. Use git in the remote directory instead.";

    private readonly ISshHostProber _prober = prober ?? throw new ArgumentNullException(nameof(prober));
    private readonly Func<SshWorkspaceTarget, CancellationToken, Task<string?>> _privateKeyOpener =
        privateKeyOpener ?? throw new ArgumentNullException(nameof(privateKeyOpener));
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public SshSandboxClient(
        ISshHostProber prober,
        SshWorkspaceTargetStore store,
        TimeProvider? time = null)
        : this(prober, store.OpenPrivateKeyAsync, time)
    {
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,32}\z")]
    private static partial Regex ProcIdRegex();

    public async Task<RunResult> RunAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        RunRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SecretEnvironment is { Count: > 0 })
            throw new SandboxBadRequestException(SecretInjectionRefusal);

        var rootPath = ValidateRootPath(target);
        var timeoutSeconds = Math.Clamp(
            request.CommandSeconds ?? request.TimeoutSeconds,
            1,
            SandboxLimits.MaxTimeoutSeconds);

        var createStash = binding.GitCheckpointMode == GitCheckpointMode.GitStash
            && !string.IsNullOrWhiteSpace(request.Checkpoint);

        var script = SshRemoteScripts.RunCommand(rootPath, request.Command, createStash);
        var stdinBytes = request.Stdin is not null ? Encoding.UTF8.GetBytes(request.Stdin) : null;

        var raw = await ExecuteTextAsync(
            target,
            script,
            stdinBytes,
            TimeSpan.FromSeconds(timeoutSeconds),
            SandboxLimits.MaxOutputBytes,
            ct);

        if (raw.TimedOut)
            return new RunResult(124, raw.Stdout, raw.Stderr, RunEnd.TimedOut, raw.OutputCut, CheckpointState.None);

        return new RunResult(raw.ExitCode, raw.Stdout, raw.Stderr, RunEnd.Exited, raw.OutputCut, CheckpointState.None);
    }

    public async Task<FileContent?> ReadFileAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        string path,
        CancellationToken ct)
    {
        var rootPath = ValidateRootPath(target);
        var rel = ValidateRelativePath(path, allowRoot: false);

        var script = SshRemoteScripts.ReadFile(rootPath, rel, SandboxLimits.MaxFileBytes);
        var raw = await ExecuteBinaryAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            SandboxLimits.MaxFileBytes + 256,
            ct);

        if (raw.ExitCode == SshRemoteScripts.ExitNotFound)
            return null;
        ThrowForContainmentExit(raw.ExitCode, raw.Stderr, isExport: false);
        if (raw.ExitCode != 0)
            throw new SandboxUnavailableException($"Failed to read remote file: {CleanErr(raw.Stderr, raw.ExitCode)}");

        var (size, bodyBytes) = SplitSizeHeader(raw.StdoutBytes);
        var cut = size > SandboxLimits.MaxFileBytes || bodyBytes.Length > SandboxLimits.MaxFileBytes;
        if (bodyBytes.Length > SandboxLimits.MaxFileBytes)
            bodyBytes = bodyBytes[..SandboxLimits.MaxFileBytes];

        var sampleLen = Math.Min(bodyBytes.Length, 8192);
        var isBinary = bodyBytes.AsSpan(0, sampleLen).IndexOf((byte)0) >= 0;
        var text = isBinary ? "" : Encoding.UTF8.GetString(bodyBytes);
        return new FileContent(text, size, cut, isBinary);
    }

    public async Task<WriteFileResult> WriteFileAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        string path,
        WriteFileRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rootPath = ValidateRootPath(target);
        var rel = ValidateRelativePath(path, allowRoot: false);

        var contentBytes = Encoding.UTF8.GetBytes(request.Text);
        if (contentBytes.Length > SandboxLimits.MaxFileBytes)
            throw new SandboxBadRequestException($"File exceeds maximum size of {SandboxLimits.MaxFileBytes} bytes.");

        var script = SshRemoteScripts.WriteFile(rootPath, rel);
        var raw = await ExecuteTextAsync(
            target,
            script,
            contentBytes,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            64 * 1024,
            ct);

        ThrowForContainmentExit(raw.ExitCode, raw.Stderr, isExport: false);
        if (raw.ExitCode != 0)
            throw new SandboxUnavailableException($"Failed to write remote file: {CleanErr(raw.Stderr, raw.ExitCode)}");

        return new WriteFileResult(CheckpointState.None);
    }

    public async Task<EditFileResult> EditFileAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        string path,
        EditFileRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var existing = await ReadFileAsync(target, binding, path, ct);
        if (existing is null)
            return new EditFileResult(EditFileOutcome.NotFound, 0, Error: "File not found.");
        if (existing.Binary)
            return new EditFileResult(EditFileOutcome.Binary, 0, Error: "Cannot edit a binary file.");
        if (existing.Cut || existing.Size > SandboxLimits.MaxFileBytes)
            return new EditFileResult(EditFileOutcome.TooLarge, 0, Error: "File is too large to edit.");

        if (string.IsNullOrEmpty(request.OldText))
            return new EditFileResult(EditFileOutcome.NotFound, 0, Error: "old_text cannot be empty.");

        if (string.Equals(request.OldText, request.NewText, StringComparison.Ordinal))
            return new EditFileResult(EditFileOutcome.Identical, 0);

        var text = existing.Text;
        var occurrences = CountOccurrences(text, request.OldText);
        if (occurrences == 0)
            return new EditFileResult(EditFileOutcome.NotFound, 0, Error: "Text to replace was not found.");
        if (occurrences > 1 && !request.ReplaceAll)
            return new EditFileResult(EditFileOutcome.MultipleMatches, 0, Error: $"Found {occurrences} matches; set replace_all or provide more context.");

        var firstIdx = text.IndexOf(request.OldText, StringComparison.Ordinal);
        var firstLine = 1;
        for (var i = 0; i < firstIdx; i++)
            if (text[i] == '\n') firstLine++;

        var updated = request.ReplaceAll
            ? text.Replace(request.OldText, request.NewText, StringComparison.Ordinal)
            : string.Concat(text.AsSpan(0, firstIdx), request.NewText, text.AsSpan(firstIdx + request.OldText.Length));

        var oldLines = CountChar(request.OldText, '\n');
        var newLines = CountChar(request.NewText, '\n');
        var lineDelta = (newLines - oldLines) * (request.ReplaceAll ? occurrences : 1);

        await WriteFileAsync(target, binding, path, new WriteFileRequest(updated, request.Checkpoint), ct);
        return new EditFileResult(EditFileOutcome.Applied, request.ReplaceAll ? occurrences : 1, CheckpointState.None, FirstLine: firstLine, LineDelta: lineDelta);
    }

    public async Task<FileListing?> ListAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        string path,
        CancellationToken ct)
    {
        var rootPath = ValidateRootPath(target);
        var rel = ValidateRelativePath(path, allowRoot: true);

        var script = SshRemoteScripts.ListDir(rootPath, rel, SandboxLimits.MaxEntries);
        var raw = await ExecuteTextAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            SandboxLimits.MaxOutputBytes,
            ct);

        if (raw.ExitCode == SshRemoteScripts.ExitNotFound)
            return null;
        ThrowForContainmentExit(raw.ExitCode, raw.Stderr, isExport: false);
        if (raw.ExitCode != 0)
            throw new SandboxUnavailableException($"Failed to list remote directory: {CleanErr(raw.Stderr, raw.ExitCode)}");

        var entries = new List<FileEntry>();
        var cut = raw.OutputCut;
        foreach (var line in raw.Stdout.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith("MS_CUT:", StringComparison.Ordinal))
            {
                if (trimmed.EndsWith(":1", StringComparison.Ordinal))
                    cut = true;
                continue;
            }
            var parts = trimmed.Split('\t', 3);
            if (parts.Length < 3) continue;
            long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            entries.Add(new FileEntry(parts[2], parts[0], size));
        }

        return new FileListing(entries, cut);
    }

    public async Task<SearchFilesResult> SearchFilesAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        SearchFilesRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rootPath = ValidateRootPath(target);
        var rel = ValidateRelativePath(request.Path, allowRoot: true);
        var maxResults = Math.Clamp(request.MaxResults, 1, 500);
        var pattern = request.Pattern ?? "";
        if (pattern.Length == 0)
            return new SearchFilesResult([], false, "ssh");

        var script = SshRemoteScripts.SearchFiles(
            rootPath,
            rel,
            pattern,
            request.Glob,
            request.CaseSensitive,
            request.Literal,
            maxResults);

        var raw = await ExecuteTextAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            SandboxLimits.MaxOutputBytes,
            ct);

        ThrowForContainmentExit(raw.ExitCode, raw.Stderr, isExport: false);
        if (raw.ExitCode != 0 && raw.ExitCode != 1)
            throw new SandboxUnavailableException($"Failed to search remote workspace: {CleanErr(raw.Stderr, raw.ExitCode)}");

        var engine = "ssh";
        var matches = new List<SearchFilesMatch>();
        var truncated = false;
        foreach (var rawLine in raw.Stdout.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line.StartsWith("MS_ENGINE:", StringComparison.Ordinal))
            {
                engine = "ssh-" + line["MS_ENGINE:".Length..].Trim();
                continue;
            }

            if (matches.Count >= maxResults)
            {
                truncated = true;
                break;
            }

            var firstColon = line.IndexOf(':');
            if (firstColon <= 0) continue;
            var secondColon = line.IndexOf(':', firstColon + 1);
            if (secondColon <= firstColon) continue;

            var matchPath = line[..firstColon];
            if (matchPath.StartsWith("./", StringComparison.Ordinal))
                matchPath = matchPath[2..];

            // Defense in depth: discard any match whose path escapes RootPath.
            if (!SshWorkspaceTarget.TryNormalizeRelativePath(matchPath, allowRoot: false, out var safePath, out _))
                continue;

            int? lineNo = int.TryParse(line.AsSpan(firstColon + 1, secondColon - firstColon - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ln)
                ? ln
                : null;
            var text = line[(secondColon + 1)..];
            matches.Add(new SearchFilesMatch(safePath, lineNo, text));
        }

        return new SearchFilesResult(matches, truncated || raw.OutputCut, engine);
    }

    public async Task<SandboxExport?> ExportAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        string path,
        long maxBytes,
        CancellationToken ct)
    {
        var rootPath = ValidateRootPath(target);
        var rel = ValidateRelativePath(path, allowRoot: false);
        var cappedMax = Math.Clamp(maxBytes, 1, SandboxLimits.MaxExportBytes);

        var script = SshRemoteScripts.ExportFile(rootPath, rel, cappedMax);
        var raw = await ExecuteBinaryAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.ExportSeconds),
            (int)Math.Min(cappedMax + 256, int.MaxValue),
            ct);

        if (raw.ExitCode == SshRemoteScripts.ExitNotFound)
            return null;
        ThrowForContainmentExit(raw.ExitCode, raw.Stderr, isExport: true);
        if (raw.ExitCode != 0)
            throw new SandboxUnavailableException($"Failed to export remote file: {CleanErr(raw.Stderr, raw.ExitCode)}");

        var (size, bodyBytes) = SplitSizeHeader(raw.StdoutBytes);
        return new SandboxExport(new MemoryStream(bodyBytes, writable: false), size, NoopDisposable.Instance);
    }

    public async Task<SandboxZip> ZipAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        CancellationToken ct)
    {
        var rootPath = ValidateRootPath(target);
        var script = SshRemoteScripts.Zip(rootPath);
        var (agent, process) = await StartSshProcessAsync(target, script, forwardLocalPort: null, ct);
        try
        {
            process.StandardInput.Close();
            var owner = new ProcessAndAgentOwner(process, agent);
            return new SandboxZip(new OwnedReadStream(process.StandardOutput.BaseStream, owner), owner);
        }
        catch
        {
            SshHostProber.TryKill(process);
            process.Dispose();
            await agent.DisposeAsync();
            throw;
        }
    }

    public async Task<WorkspaceUsage> UsageAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        CancellationToken ct)
    {
        var rootPath = ValidateRootPath(target);
        var script = SshRemoteScripts.Usage(rootPath, SandboxLimits.MaxUsageEntries);
        var raw = await ExecuteTextAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            64 * 1024,
            ct);

        if (raw.ExitCode != 0)
            throw new SandboxUnavailableException($"Failed to compute remote workspace usage: {CleanErr(raw.Stderr, raw.ExitCode)}");

        var parts = raw.Stdout.Trim().Split('\t');
        if (parts.Length < 3)
            return new WorkspaceUsage(0, 0, false);

        long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var files);
        long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes);
        var cut = parts[2] == "1";
        return new WorkspaceUsage(files, bytes, cut);
    }

    public Task<SandboxStatus> StatusAsync(CancellationToken ct) =>
        Task.FromResult(new SandboxStatus("ssh", true, [], SandboxProtocol.Current));

    public Task<bool> RestoreAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        string checkpoint,
        bool replaceCopy,
        CancellationToken ct) =>
        Task.FromResult(false);

    public async Task<StartProcessResult> StartProcessAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        StartProcessRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SecretEnvironment is { Count: > 0 })
            throw new SandboxBadRequestException(SecretInjectionRefusal);

        var rootPath = ValidateRootPath(target);
        var stateDir = SshRemoteScripts.ProcStateDir(target.OrgId, target.Id, binding.WorkspaceKey);
        var procId = Guid.NewGuid().ToString("N")[..16];
        var startedAt = _time.GetUtcNow();

        var script = SshRemoteScripts.StartProcess(
            rootPath,
            stateDir,
            procId,
            request.Command,
            request.Name,
            startedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

        var raw = await ExecuteTextAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            16 * 1024,
            ct);

        if (raw.ExitCode != 0)
            throw new SandboxUnavailableException($"Failed to start remote process: {CleanErr(raw.Stderr, raw.ExitCode)}");

        int? pid = int.TryParse(raw.Stdout.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
        var info = new BackgroundProcessInfo(
            procId,
            request.Name,
            request.Command,
            pid,
            BackgroundProcessStatuses.Running,
            ExitCode: null,
            startedAt,
            FinishedAt: null);
        return new StartProcessResult(info, CheckpointState.None);
    }

    public async Task<ProcessListResult> ListProcessesAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        CancellationToken ct)
    {
        var stateDir = SshRemoteScripts.ProcStateDir(target.OrgId, target.Id, binding.WorkspaceKey);
        var script = SshRemoteScripts.ListProcesses(stateDir);
        var raw = await ExecuteTextAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            256 * 1024,
            ct);

        if (raw.ExitCode != 0)
            throw new SandboxUnavailableException($"Failed to list remote processes: {CleanErr(raw.Stderr, raw.ExitCode)}");

        var list = new List<BackgroundProcessInfo>();
        foreach (var line in raw.Stdout.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0) continue;
            var parts = trimmed.Split('\t', 8);
            if (parts.Length < 8) continue;
            list.Add(ParseProcessInfo(parts[0], parts[1], parts[2], parts[3], parts[4], parts[5], parts[6], parts[7]));
        }

        return new ProcessListResult(list);
    }

    public async Task<ProcessLogsResult?> GetProcessAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        string id,
        int tailLines,
        CancellationToken ct)
    {
        if (!IsValidProcId(id))
            return null;

        var stateDir = SshRemoteScripts.ProcStateDir(target.OrgId, target.Id, binding.WorkspaceKey);
        var safeTail = Math.Clamp(tailLines, 1, 2000);
        var script = SshRemoteScripts.GetProcess(stateDir, id, safeTail);

        var raw = await ExecuteTextAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            SandboxLimits.MaxOutputBytes,
            ct);

        if (raw.ExitCode == SshRemoteScripts.ExitNotFound)
            return null;
        if (raw.ExitCode != 0)
            throw new SandboxUnavailableException($"Failed to read remote process logs: {CleanErr(raw.Stderr, raw.ExitCode)}");

        var metaIdx = raw.Stdout.IndexOf("MS_META:", StringComparison.Ordinal);
        if (metaIdx < 0)
            return null;

        var metaEnd = raw.Stdout.IndexOf('\n', metaIdx);
        var metaLine = (metaEnd >= 0 ? raw.Stdout[(metaIdx + 8)..metaEnd] : raw.Stdout[(metaIdx + 8)..]).TrimEnd('\r');
        var metaParts = metaLine.Split('\t', 7);
        if (metaParts.Length < 7)
            return null;

        var info = ParseProcessInfo(id, metaParts[0], metaParts[1], metaParts[2], metaParts[3], metaParts[4], metaParts[5], metaParts[6]);
        var stdout = ExtractSection(raw.Stdout, "MS_STDOUT_BEGIN\n", "\nMS_STDOUT_END");
        var stderr = ExtractSection(raw.Stdout, "MS_STDERR_BEGIN\n", "\nMS_STDERR_END");
        return new ProcessLogsResult(info, stdout, stderr, raw.OutputCut);
    }

    public async Task<bool> SendProcessInputAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        string id,
        ProcessInputRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsValidProcId(id))
            return false;

        var stateDir = SshRemoteScripts.ProcStateDir(target.OrgId, target.Id, binding.WorkspaceKey);
        var script = SshRemoteScripts.SendProcessInput(stateDir, id);
        var raw = await ExecuteTextAsync(
            target,
            script,
            Encoding.UTF8.GetBytes(request.Input),
            TimeSpan.FromSeconds(10),
            16 * 1024,
            ct);

        return raw.ExitCode == 0;
    }

    public async Task<BackgroundProcessInfo?> KillProcessAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        string id,
        CancellationToken ct)
    {
        if (!IsValidProcId(id))
            return null;

        var stateDir = SshRemoteScripts.ProcStateDir(target.OrgId, target.Id, binding.WorkspaceKey);
        var script = SshRemoteScripts.KillProcess(stateDir, id);
        var raw = await ExecuteTextAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            16 * 1024,
            ct);

        if (raw.ExitCode == SshRemoteScripts.ExitNotFound)
            return null;
        if (raw.ExitCode != 0)
            throw new SandboxUnavailableException($"Failed to kill remote process: {CleanErr(raw.Stderr, raw.ExitCode)}");

        var metaIdx = raw.Stdout.IndexOf("MS_META:", StringComparison.Ordinal);
        if (metaIdx >= 0)
        {
            var metaLine = raw.Stdout[(metaIdx + 8)..].Trim();
            var parts = metaLine.Split('\t', 5);
            if (parts.Length >= 5)
                return ParseProcessInfo(id, BackgroundProcessStatuses.Killed, parts[0], "", parts[1], parts[2], parts[3], parts[4]);
        }

        return new BackgroundProcessInfo(id, null, "", null, BackgroundProcessStatuses.Killed, null, null, _time.GetUtcNow());
    }

    public async Task StopAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct)
    {
        var stateDir = SshRemoteScripts.ProcStateDir(target.OrgId, target.Id, binding.WorkspaceKey);
        var script = SshRemoteScripts.StopWorkspaceProcesses(stateDir);
        await ExecuteTextAsync(
            target,
            script,
            stdinBytes: null,
            TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds),
            16 * 1024,
            ct);
    }

    /// <summary>
    /// Stops tracked background processes for <paramref name="binding"/> and cleans up the remote process-tracking dir.
    /// <b>NEVER deletes <see cref="SshWorkspaceTarget.RootPath"/>.</b>
    /// </summary>
    public Task DeleteWorkspaceAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct) =>
        StopAsync(target, binding, ct);

    public async Task<Stream> OpenTcpAsync(
        SshWorkspaceTarget target,
        WorkspaceBinding binding,
        int port,
        CancellationToken ct)
    {
        if (!PreviewPort.IsAllowed(port))
            throw new SandboxBadRequestException($"Port {port} is not allowed for live preview.");

        var (agent, process) = await StartSshProcessAsync(target, remoteCommand: null, forwardLocalPort: port, ct);
        return new SshTunnelStream(process, agent);
    }

    private async Task<(LocalSshAgentSocket Agent, Process Process)> StartSshProcessAsync(
        SshWorkspaceTarget target,
        string? remoteCommand,
        int? forwardLocalPort,
        CancellationToken ct)
    {
        ResolvedSshAddress resolved;
        try
        {
            resolved = await _prober.ResolveAndCheckAsync(
                target.OrgId,
                target.Host,
                target.Port,
                target.IsPersonal,
                target.AllowSelfHost,
                target.PinnedAddresses,
                ct);
        }
        catch (FetchRefusedException ex)
        {
            throw new SandboxUnavailableException(ex.Message);
        }

        var privateKeyPem = await _privateKeyOpener(target, ct);
        if (string.IsNullOrWhiteSpace(privateKeyPem))
            throw new SandboxUnavailableException("The SSH private key for this target could not be opened.");

        if (!SshSignerKey.TryParse(privateKeyPem, "meshstead", out var signer) || signer is null)
            throw new SandboxUnavailableException("The SSH private key for this target could not be parsed.");

        var agent = await LocalSshAgentSocket.CreateAsync(
            signer,
            target.PinnedHostKeyType,
            target.PinnedHostKeyBase64,
            ct);

        try
        {
            var psi = agent.CreateSshStartInfo(
                resolved.Port,
                target.Username,
                resolved.DialAddress,
                remoteCommand,
                forwardLocalPort);

            var process = Process.Start(psi)
                ?? throw new SandboxUnavailableException("Could not start ssh client.");

            return (agent, process);
        }
        catch
        {
            await agent.DisposeAsync();
            throw;
        }
    }

    private async Task<TextExecResult> ExecuteTextAsync(
        SshWorkspaceTarget target,
        string remoteScript,
        byte[]? stdinBytes,
        TimeSpan timeout,
        int maxOutputBytes,
        CancellationToken ct)
    {
        var bin = await ExecuteBinaryAsync(target, remoteScript, stdinBytes, timeout, maxOutputBytes, ct);
        return new TextExecResult(
            bin.ExitCode,
            Encoding.UTF8.GetString(bin.StdoutBytes),
            Encoding.UTF8.GetString(bin.StderrBytes),
            bin.TimedOut,
            bin.OutputCut);
    }

    private async Task<BinaryExecResult> ExecuteBinaryAsync(
        SshWorkspaceTarget target,
        string remoteScript,
        byte[]? stdinBytes,
        TimeSpan timeout,
        int maxOutputBytes,
        CancellationToken ct)
    {
        var (agent, process) = await StartSshProcessAsync(target, remoteScript, forwardLocalPort: null, ct);
        await using (agent)
        using (process)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            var stdoutTask = ReadCappedAsync(process.StandardOutput.BaseStream, maxOutputBytes, timeoutCts.Token);
            var stderrTask = ReadCappedAsync(process.StandardError.BaseStream, Math.Min(maxOutputBytes, 256 * 1024), timeoutCts.Token);

            var stdinTask = WriteAndCloseStdinAsync(process.StandardInput.BaseStream, stdinBytes, timeoutCts.Token);

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                SshHostProber.TryKill(process);
                if (ct.IsCancellationRequested)
                    throw;
                timedOut = true;
            }

            try { await stdinTask; } catch { }
            var (stdoutBytes, stdoutCut) = await SafeAwaitAsync(stdoutTask);
            var (stderrBytes, stderrCut) = await SafeAwaitAsync(stderrTask);

            var exitCode = timedOut ? 124 : process.ExitCode;
            return new BinaryExecResult(exitCode, stdoutBytes, stderrBytes, timedOut, stdoutCut || stderrCut);
        }
    }

    private static async Task WriteAndCloseStdinAsync(Stream stdin, byte[]? bytes, CancellationToken ct)
    {
        try
        {
            if (bytes is { Length: > 0 })
                await stdin.WriteAsync(bytes, ct);
            await stdin.FlushAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Remote process closed stdin early.
        }
        finally
        {
            try { stdin.Close(); } catch { }
        }
    }

    private static async Task<(byte[] Bytes, bool Cut)> ReadCappedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[Math.Min(16_384, Math.Max(1024, maxBytes))];
        var cut = false;
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buf, ct);
                if (n == 0)
                    break;

                if (ms.Length < maxBytes)
                {
                    var take = (int)Math.Min(n, maxBytes - ms.Length);
                    ms.Write(buf, 0, take);
                    if (take < n)
                        cut = true;
                }
                else
                {
                    cut = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Process exited or timed out.
        }

        return (ms.ToArray(), cut);
    }

    private static async Task<(byte[] Bytes, bool Cut)> SafeAwaitAsync(Task<(byte[] Bytes, bool Cut)> task)
    {
        try
        {
            return await task;
        }
        catch
        {
            return ([], true);
        }
    }

    private static (long Size, byte[] Body) SplitSizeHeader(byte[] raw)
    {
        var prefix = "MS_SIZE:"u8;
        if (raw.Length < prefix.Length || !raw.AsSpan(0, prefix.Length).SequenceEqual(prefix))
            return (raw.Length, raw);

        var nl = raw.AsSpan(prefix.Length).IndexOf((byte)'\n');
        if (nl < 0)
            return (raw.Length, raw);

        var sizeStr = Encoding.ASCII.GetString(raw.AsSpan(prefix.Length, nl)).Trim();
        long.TryParse(sizeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
        var bodyOffset = prefix.Length + nl + 1;
        var body = bodyOffset < raw.Length ? raw[bodyOffset..] : [];
        return (size, body);
    }

    private static string ValidateRootPath(SshWorkspaceTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!SshWorkspaceTarget.TryNormalizeRootPath(target.RootPath, out var root, out var err))
            throw new SandboxBadRequestException(err ?? "Invalid SSH root path.");
        return root;
    }

    private static string ValidateRelativePath(string path, bool allowRoot)
    {
        if (!SshWorkspaceTarget.TryNormalizeRelativePath(path, allowRoot, out var norm, out var err))
            throw new SandboxBadRequestException(err ?? "Invalid workspace path.");
        return norm;
    }

    private static bool IsValidProcId(string? id) => !string.IsNullOrEmpty(id) && ProcIdRegex().IsMatch(id);

    private static void ThrowForContainmentExit(int exitCode, string stderr, bool isExport)
    {
        switch (exitCode)
        {
            case SshRemoteScripts.ExitOutsideRoot:
                throw new SandboxBadRequestException("Path escapes the configured SSH workspace root.");
            case SshRemoteScripts.ExitIsSymlink:
                throw new SandboxBadRequestException(isExport
                    ? ExportProblems.IsALink
                    : "Symlinks are not followed on SSH workspaces.");
            case SshRemoteScripts.ExitNotAFile:
                throw new SandboxBadRequestException(ExportProblems.NotAFile);
            case SshRemoteScripts.ExitNotADir:
                throw new SandboxBadRequestException(ExportProblems.NotAFolder);
            case SshRemoteScripts.ExitTooLarge:
                throw new SandboxBadRequestException(ExportProblems.TooLarge);
            case 255:
                throw new SandboxUnavailableException($"SSH connection failed: {CleanErr(stderr, exitCode)}");
        }
    }

    private static string CleanErr(string stderr, int exitCode)
    {
        var trimmed = stderr.Trim();
        if (trimmed.Length == 0)
            return $"exit code {exitCode}";
        return trimmed.Length > 300 ? trimmed[..300] : trimmed;
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var pos = 0;
        while ((pos = text.IndexOf(needle, pos, StringComparison.Ordinal)) >= 0)
        {
            count++;
            pos += needle.Length;
        }
        return count;
    }

    private static int CountChar(string s, char ch)
    {
        var count = 0;
        foreach (var c in s)
            if (c == ch) count++;
        return count;
    }

    private static BackgroundProcessInfo ParseProcessInfo(
        string id,
        string status,
        string pidStr,
        string exitStr,
        string startedStr,
        string finishedStr,
        string name,
        string cmd)
    {
        int? pid = int.TryParse(pidStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
        int? exitCode = int.TryParse(exitStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ec) ? ec : null;
        DateTimeOffset? startedAt = DateTimeOffset.TryParse(startedStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var st) ? st : null;
        DateTimeOffset? finishedAt = DateTimeOffset.TryParse(finishedStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var fin) ? fin : null;
        return new BackgroundProcessInfo(
            id,
            string.IsNullOrEmpty(name) ? null : name,
            cmd,
            pid,
            status,
            exitCode,
            startedAt,
            finishedAt);
    }

    private static string ExtractSection(string text, string beginMarker, string endMarker)
    {
        var start = text.IndexOf(beginMarker, StringComparison.Ordinal);
        if (start < 0) return "";
        start += beginMarker.Length;
        var end = text.IndexOf(endMarker, start, StringComparison.Ordinal);
        if (end < 0) return text[start..];
        return text[start..end];
    }

    private readonly record struct TextExecResult(int ExitCode, string Stdout, string Stderr, bool TimedOut, bool OutputCut);
    private readonly record struct BinaryExecResult(int ExitCode, byte[] StdoutBytes, byte[] StderrBytes, bool TimedOut, bool OutputCut)
    {
        public string Stderr => Encoding.UTF8.GetString(StderrBytes);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class ProcessAndAgentOwner(Process process, LocalSshAgentSocket agent) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            SshHostProber.TryKill(process);
            process.Dispose();
            agent.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private sealed class OwnedReadStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) owner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Bidirectional stdio stream backed by <c>ssh -W 127.0.0.1:&lt;port&gt;</c> and its ephemeral agent socket.</summary>
    private sealed class SshTunnelStream(Process process, LocalSshAgentSocket agent) : Stream
    {
        private readonly Stream _readStream = process.StandardOutput.BaseStream;
        private readonly Stream _writeStream = process.StandardInput.BaseStream;
        private int _disposed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => _writeStream.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _writeStream.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _readStream.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _readStream.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _readStream.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => _writeStream.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _writeStream.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _writeStream.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { _writeStream.Close(); } catch { }
                SshHostProber.TryKill(process);
                process.Dispose();
                agent.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { _writeStream.Close(); } catch { }
                SshHostProber.TryKill(process);
                process.Dispose();
                await agent.DisposeAsync();
            }
            await base.DisposeAsync();
        }
    }
}
