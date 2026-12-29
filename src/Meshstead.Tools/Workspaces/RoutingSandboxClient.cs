using System.Text.Json;
using Marten;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Decorates an <see cref="ISandboxClient"/> to route bound personal workspaces (<c>p-{personId}-{agentId}</c>)
/// and bound shared-room workspaces (<c>r-{roomId}</c>) to a paired <c>meshstead-node</c> device via
/// <see cref="INodeBridge.InvokeWorkspaceAsync"/>.
/// Unbound keys, scratch (<c>s-*</c>), MCP (<c>m-*</c>), invalid keys, and <see cref="StatusAsync"/>
/// bypass directly to <see cref="Inner"/> with zero database lookups.
/// </summary>
public sealed class RoutingSandboxClient(
    ISandboxClient inner,
    INodeBridge nodeBridge,
    Func<string, CancellationToken, Task<WorkspaceBinding?>> bindingLookup,
    ISshWorkspaceSandboxClient? sshClient = null,
    Func<WorkspaceBinding, CancellationToken, Task<SshWorkspaceTargetContext?>>? sshTargetContextLookup = null) : ISandboxClient
{
    public const string MissingContextRefusal =
        "Personal device workspace access is not permitted in this execution context.";

    public const string MissingSshContextRefusal =
        "SSH remote workspace access is not permitted in this execution context.";

    public const string SshNotConfiguredRefusal =
        "SSH remote workspace support is not configured on this server.";

    public const string SshRestoreRefusal =
        "Snapshot undo/restore is not supported on SSH remote workspaces; use git in the remote directory instead.";

    public const string SecretInjectionRefusal =
        "Meshstead vault secret injection requires Managed Sandbox; use local WSL credentials or switch this room to Managed Sandbox.";

    public const string RestoreRefusal =
        "Snapshot undo/restore is only available in Managed Sandbox; use git in this WSL workspace.";

    public const string OpenTcpRefusal =
        "Live web preview port tunneling is only available in Managed Sandbox in Slice 1.";

    public const string ZipRefusal =
        "Room ZIP archive export does not include personal WSL device files.";

    public const string DefaultOfflineMessage =
        "Your paired WSL device is offline. Reconnect meshstead-node or switch this room to Managed Sandbox.";

    public const string DefaultPausedMessage =
        "Your paired WSL device is paused. Resume it in Devices or switch this room to Managed Sandbox.";

    public RoutingSandboxClient(ISandboxClient inner, INodeBridge nodeBridge, IDocumentStore store)
        : this(inner, nodeBridge, async (workspaceKey, ct) =>
        {
            await using var query = store.QuerySession();
            return await new WorkspaceBindingStore(query).GetByWorkspaceKeyAsync(workspaceKey, ct);
        }, sshClient: null, sshTargetContextLookup: null)
    {
    }

    public ISandboxClient Inner { get; } = inner ?? throw new ArgumentNullException(nameof(inner));

    public bool HasManagedSandbox => Inner is not NoSandboxClient;

    public async Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.RunAsync(workspace, request, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOnly, ct);
            return await RequireSshClient().RunAsync(target, binding, request, ct);
        }

        if (request.SecretEnvironment is { Count: > 0 })
            throw new SandboxBadRequestException(SecretInjectionRefusal);

        // Wall 3: CodeModeToken and GitTransports are never transmitted over SignalR to a personal node.
        var timeoutSeconds = Math.Clamp(request.CommandSeconds ?? request.TimeoutSeconds, 1, SandboxLimits.MaxTimeoutSeconds);
        var args = new WsRunArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            request.Command,
            request.Stdin,
            timeoutSeconds,
            WorktreeBranch: binding.WorktreeBranch,
            CheckpointId: request.Checkpoint,
            CheckpointMode: ResolveCheckpointMode(binding, request.Checkpoint));

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.Run,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsRunArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsRunReply, NodeWorkspaceToolNames.Run);
        return new RunResult(
            reply.ExitCode,
            reply.Stdout,
            reply.Stderr,
            reply.TimedOut ? RunEnd.TimedOut : RunEnd.Exited,
            reply.OutputCut,
            reply.CheckpointCreated ? CheckpointState.Created : CheckpointState.None);
    }

    public async Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.ReadFileAsync(workspace, path, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOrReadOnlyViewer, ct);
            return await RequireSshClient().ReadFileAsync(target, binding, path, ct);
        }

        var args = new WsReadFileArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            path,
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.ReadFile,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsReadFileArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsReadFileReply, NodeWorkspaceToolNames.ReadFile);
        return reply.Found ? new FileContent(reply.Text, reply.Size, reply.Cut, reply.Binary) : null;
    }

    public async Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.WriteFileAsync(workspace, path, request, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOnly, ct);
            return await RequireSshClient().WriteFileAsync(target, binding, path, request, ct);
        }

        var args = new WsWriteFileArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            path,
            request.Text,
            WorktreeBranch: binding.WorktreeBranch,
            CheckpointId: request.Checkpoint,
            CheckpointMode: ResolveCheckpointMode(binding, request.Checkpoint));

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.WriteFile,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsWriteFileArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsWriteFileReply, NodeWorkspaceToolNames.WriteFile);
        return new WriteFileResult(reply.CheckpointCreated ? CheckpointState.Created : CheckpointState.None);
    }

    public async Task<EditFileResult> EditFileAsync(string workspace, string path, EditFileRequest request, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.EditFileAsync(workspace, path, request, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOnly, ct);
            return await RequireSshClient().EditFileAsync(target, binding, path, request, ct);
        }

        var args = new WsEditFileArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            path,
            [new WsFileEdit(request.OldText, request.NewText, request.ReplaceAll)],
            WorktreeBranch: binding.WorktreeBranch,
            CheckpointId: request.Checkpoint,
            CheckpointMode: ResolveCheckpointMode(binding, request.Checkpoint));

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.EditFile,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsEditFileArgs),
            ct);

        if (!result.Ok)
        {
            if (TryMapEditFailure(result) is { } mapped)
                return mapped;
            EnsureOk(result);
        }

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsEditFileReply, NodeWorkspaceToolNames.EditFile);
        return new EditFileResult(
            EditFileOutcome.Applied,
            reply.ReplacementsApplied,
            reply.CheckpointCreated ? CheckpointState.Created : CheckpointState.None);
    }

    public async Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.ListAsync(workspace, path, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOrReadOnlyViewer, ct);
            return await RequireSshClient().ListAsync(target, binding, path, ct);
        }

        var args = new WsListArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            path,
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.List,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsListArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsListReply, NodeWorkspaceToolNames.List);
        if (!reply.Found)
            return null;

        return new FileListing([.. reply.Entries.Select(e => new FileEntry(e.Name, e.Kind, e.Size))], reply.Cut);
    }

    public async Task<SearchFilesResult> SearchFilesAsync(string workspace, SearchFilesRequest request, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.SearchFilesAsync(workspace, request, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOrReadOnlyViewer, ct);
            return await RequireSshClient().SearchFilesAsync(target, binding, request, ct);
        }

        var args = new WsSearchFilesArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            request.Pattern ?? "",
            Path: request.Path,
            IncludeGlob: request.Glob,
            CaseSensitive: request.CaseSensitive,
            FixedStrings: request.Literal,
            MaxResults: request.MaxResults,
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.SearchFiles,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsSearchFilesArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsSearchFilesReply, NodeWorkspaceToolNames.SearchFiles);
        return new SearchFilesResult(
            [.. reply.Matches.Select(m => new SearchFilesMatch(m.Path, m.Line, m.Text))],
            reply.Truncated,
            Engine: "node");
    }

    public async Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.ExportAsync(workspace, path, maxBytes, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOrReadOnlyViewer, ct);
            return await RequireSshClient().ExportAsync(target, binding, path, maxBytes, ct);
        }

        var args = new WsExportFileArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            path,
            maxBytes,
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.ExportFile,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsExportFileArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsExportFileReply, NodeWorkspaceToolNames.ExportFile);
        if (!reply.Found)
            return null;
        if (reply.TooLarge)
            throw new SandboxBadRequestException(ExportProblems.TooLarge);

        var bytes = result.BinaryBytes ?? [];
        var size = reply.Size > 0 ? reply.Size : bytes.Length;
        return new SandboxExport(new MemoryStream(bytes, writable: false), size, NoopDisposable.Instance);
    }

    public async Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.UsageAsync(workspace, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOrReadOnlyViewer, ct);
            return await RequireSshClient().UsageAsync(target, binding, ct);
        }

        var args = new WsUsageArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.Usage,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsUsageArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsUsageReply, NodeWorkspaceToolNames.Usage);
        return new WorkspaceUsage(reply.Files, reply.Bytes, reply.Cut);
    }

    public async Task<StartProcessResult> StartProcessAsync(string workspace, StartProcessRequest request, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.StartProcessAsync(workspace, request, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOnly, ct);
            return await RequireSshClient().StartProcessAsync(target, binding, request, ct);
        }

        if (request.SecretEnvironment is { Count: > 0 })
            throw new SandboxBadRequestException(SecretInjectionRefusal);

        var args = new WsProcessStartArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            request.Command,
            WorkingDirectory: null,
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.ProcessStart,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsProcessStartArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsProcessInfoReply, NodeWorkspaceToolNames.ProcessStart);
        return new StartProcessResult(ToProcessInfo(reply), CheckpointState.None);
    }

    public async Task<ProcessListResult> ListProcessesAsync(string workspace, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.ListProcessesAsync(workspace, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.ProcessPoll, ct);
            return await RequireSshClient().ListProcessesAsync(target, binding, ct);
        }

        var args = new WsProcessListArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.ProcessList,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsProcessListArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsProcessListReply, NodeWorkspaceToolNames.ProcessList);
        return new ProcessListResult([.. reply.Processes.Select(ToProcessInfo)]);
    }

    public async Task<ProcessLogsResult?> GetProcessAsync(string workspace, string id, int tailLines, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.GetProcessAsync(workspace, id, tailLines, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.ProcessPoll, ct);
            return await RequireSshClient().GetProcessAsync(target, binding, id, tailLines, ct);
        }

        var args = new WsProcessGetArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            id,
            tailLines,
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.ProcessGet,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsProcessGetArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsProcessGetReply, NodeWorkspaceToolNames.ProcessGet);
        if (!reply.Found || reply.Process is null)
            return null;

        return new ProcessLogsResult(ToProcessInfo(reply.Process), reply.Stdout, reply.Stderr, reply.Truncated);
    }

    public async Task<bool> SendProcessInputAsync(string workspace, string id, ProcessInputRequest request, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.SendProcessInputAsync(workspace, id, request, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOnly, ct);
            return await RequireSshClient().SendProcessInputAsync(target, binding, id, request, ct);
        }

        var args = new WsProcessInputArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            id,
            request.Input,
            CloseStdin: false,
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.ProcessInput,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsProcessInputArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsProcessInputReply, NodeWorkspaceToolNames.ProcessInput);
        return reply.Accepted;
    }

    public async Task<BackgroundProcessInfo?> KillProcessAsync(string workspace, string id, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.KillProcessAsync(workspace, id, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOnly, ct);
            return await RequireSshClient().KillProcessAsync(target, binding, id, ct);
        }

        var args = new WsProcessKillArgs(
            binding.WorkspaceKey,
            binding.RootAlias,
            ToMode(binding.TargetKind),
            id,
            WorktreeBranch: binding.WorktreeBranch);

        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.ProcessKill,
            JsonSerializer.Serialize(args, NodeProtocolJsonContext.Default.WsProcessKillArgs),
            ct);
        EnsureOk(result);

        var reply = Deserialize(result.PayloadJson, NodeProtocolJsonContext.Default.WsProcessKillReply, NodeWorkspaceToolNames.ProcessKill);
        if (!reply.Stopped)
            return null;

        return new BackgroundProcessInfo(
            Id: id,
            Name: null,
            Command: "",
            Pid: null,
            Status: BackgroundProcessStatuses.Killed,
            ExitCode: null,
            StartedAt: null,
            FinishedAt: null);
    }

    public async Task<WorkspaceManifest?> ManifestAsync(string workspace, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.ManifestAsync(workspace, ct);

        return null;
    }

    public async Task StopAsync(string workspace, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
        {
            await Inner.StopAsync(workspace, ct);
            return;
        }

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            using var _ssh = WorkspaceExecutionContext.PushLifecycleCleanup();
            var target = await AuthorizeSshAsync(binding, SshAccessMode.LifecycleCleanup, ct);
            await RequireSshClient().StopAsync(target, binding, ct);
            return;
        }

        using var _ = WorkspaceExecutionContext.PushLifecycleCleanup();
        var stopArgs = new WsProcessStopWorkspaceArgs(binding.WorkspaceKey);
        var result = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.ProcessStopWorkspace,
            JsonSerializer.Serialize(stopArgs, NodeProtocolJsonContext.Default.WsProcessStopWorkspaceArgs),
            ct);

        if (!result.Ok && !IsOfflineOrPaused(result.ErrorCode))
            EnsureOk(result);
    }

    public async Task DeleteWorkspaceAsync(string workspace, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
        {
            await Inner.DeleteWorkspaceAsync(workspace, ct);
            return;
        }

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            // Never delete target.RootPath — only stop tracked background processes.
            using var _ssh = WorkspaceExecutionContext.PushLifecycleCleanup();
            var target = await AuthorizeSshAsync(binding, SshAccessMode.LifecycleCleanup, ct);
            await RequireSshClient().DeleteWorkspaceAsync(target, binding, ct);
            return;
        }

        using var _ = WorkspaceExecutionContext.PushLifecycleCleanup();
        var stopArgs = new WsProcessStopWorkspaceArgs(binding.WorkspaceKey);
        var stopResult = await InvokeAsync(
            binding,
            NodeWorkspaceToolNames.ProcessStopWorkspace,
            JsonSerializer.Serialize(stopArgs, NodeProtocolJsonContext.Default.WsProcessStopWorkspaceArgs),
            ct);

        if (!stopResult.Ok)
        {
            if (IsOfflineOrPaused(stopResult.ErrorCode))
                return;
            EnsureOk(stopResult);
        }

        // [P0] NEVER delete host files on NodeDirect. Only remove isolated git worktrees or git clones.
        if (binding.TargetKind == WorkspaceTargetKind.NodeWorktree)
        {
            var removeArgs = new WsWorktreeRemoveArgs(binding.WorkspaceKey, binding.RootAlias);
            var removeResult = await InvokeAsync(
                binding,
                NodeWorkspaceToolNames.WorktreeRemove,
                JsonSerializer.Serialize(removeArgs, NodeProtocolJsonContext.Default.WsWorktreeRemoveArgs),
                ct);

            if (!removeResult.Ok && !IsOfflineOrPaused(removeResult.ErrorCode))
                EnsureOk(removeResult);
            return;
        }

        if (binding.TargetKind == WorkspaceTargetKind.NodeClone)
        {
            var removeArgs = new WsCloneRemoveArgs(binding.WorkspaceKey, binding.RootAlias);
            var removeResult = await InvokeAsync(
                binding,
                NodeWorkspaceToolNames.CloneRemove,
                JsonSerializer.Serialize(removeArgs, NodeProtocolJsonContext.Default.WsCloneRemoveArgs),
                ct);

            if (!removeResult.Ok && !IsOfflineOrPaused(removeResult.ErrorCode))
                EnsureOk(removeResult);
        }
    }

    public async Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
        {
            await Inner.DeleteCheckpointsAsync(workspace, ids, ct);
            return;
        }
    }

    public Task<bool> RestoreAsync(string workspace, string checkpoint, CancellationToken ct) =>
        RestoreAsync(workspace, checkpoint, replaceCopy: false, ct);

    public async Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.RestoreAsync(workspace, checkpoint, replaceCopy, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
            throw new SandboxBadRequestException(SshRestoreRefusal);

        throw new SandboxBadRequestException(RestoreRefusal);
    }

    public Task<SandboxStatus> StatusAsync(CancellationToken ct) => Inner.StatusAsync(ct);

    public Task<IReadOnlyList<string>?> ListWorkspacesAsync(CancellationToken ct) => Inner.ListWorkspacesAsync(ct);

    public async Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.ListPortsAsync(workspace, ct);

        return new ListeningPorts([], Running: false);
    }

    public async Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.OpenTcpAsync(workspace, port, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOrReadOnlyViewer, ct);
            return await RequireSshClient().OpenTcpAsync(target, binding, port, ct);
        }

        // SandboxTcpConnectException lives in Meshstead.Sandbox.Abstractions (not referenced by Meshstead.Tools);
        // SandboxBadRequestException derives from SandboxUnavailableException so WorkspacePreviewTool reports the message cleanly.
        throw new SandboxBadRequestException(OpenTcpRefusal);
    }

    public async Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct)
    {
        var binding = await ResolveBindingAsync(workspace, ct);
        if (binding is null)
            return await Inner.ZipAsync(workspace, ct);

        if (binding.TargetKind == WorkspaceTargetKind.SshHost)
        {
            var target = await AuthorizeSshAsync(binding, SshAccessMode.TurnOrReadOnlyViewer, ct);
            return await RequireSshClient().ZipAsync(target, binding, ct);
        }

        throw new SandboxUnavailableException(ZipRefusal);
    }

    private async Task<WorkspaceBinding?> ResolveBindingAsync(string workspace, CancellationToken ct)
    {
        if (!WorkspaceKey.IsValid(workspace)
            || WorkspaceKey.IsScratch(workspace)
            || WorkspaceKey.IsMcp(workspace)
            || (WorkspaceKey.PersonOf(workspace) is null && WorkspaceKey.RoomOf(workspace) is null))
        {
            return null;
        }

        var binding = await bindingLookup(workspace, ct);
        if (binding is null || binding.TargetKind == WorkspaceTargetKind.ManagedSandbox)
            return null;

        return binding;
    }

    private enum SshAccessMode
    {
        TurnOnly,
        TurnOrReadOnlyViewer,
        ProcessPoll,
        LifecycleCleanup,
    }

    private ISshWorkspaceSandboxClient RequireSshClient() =>
        sshClient ?? throw new SandboxUnavailableException(SshNotConfiguredRefusal);

    private async Task<SshWorkspaceTarget> AuthorizeSshAsync(
        WorkspaceBinding binding,
        SshAccessMode mode,
        CancellationToken ct)
    {
        if (sshTargetContextLookup is null)
            throw new SandboxUnavailableException(SshNotConfiguredRefusal);

        var scope = WorkspaceExecutionContext.Current;
        if (scope is null || scope.Kind == WorkspaceCallerKind.None)
            throw new SandboxBadRequestException(MissingSshContextRefusal);

        var ctx = await sshTargetContextLookup(binding, ct);
        if (ctx is null || ctx.Target.OrgId != binding.OrgId)
            throw new SandboxUnavailableException(SshWorkspaceTargetAccess.TargetNotFoundRefusal);

        var bindingMatchesKind = ctx.Target.IsPersonal
            ? binding.RoomId is null
            : binding.RoomId is not null && binding.RoomId == ctx.Room?.Id;
        if (!bindingMatchesKind)
        {
            throw new SandboxBadRequestException(ctx.Target.IsPersonal
                ? SshWorkspaceTargetAccess.SharedRoomRefusal
                : SshWorkspaceTargetAccess.PrivateRoomRefusal);
        }

        switch (scope.Kind)
        {
            case WorkspaceCallerKind.Turn when scope.Turn is not null && mode is SshAccessMode.TurnOnly or SshAccessMode.TurnOrReadOnlyViewer or SshAccessMode.ProcessPoll:
            {
                var refusal = SshWorkspaceTargetAccess.RefusalReasonForTurn(
                    ctx.Target,
                    ctx.Org,
                    scope.Turn,
                    ctx.Room,
                    ctx.OwnerIsActive,
                    parentSubagentRunId: scope.ParentSubagentRunId,
                    delegationDepth: scope.DelegationDepth);
                if (refusal is not null)
                    throw new SandboxBadRequestException(refusal);
                return ctx.Target;
            }
            case WorkspaceCallerKind.Viewer when scope.ViewerPersonId is { } viewerId && mode == SshAccessMode.TurnOrReadOnlyViewer:
            {
                if (!SshWorkspaceTargetAccess.IsViewerAllowed(ctx.Target, ctx.Org, viewerId, ctx.Room, ctx.OwnerIsActive))
                    throw new SandboxBadRequestException(MissingSshContextRefusal);
                return ctx.Target;
            }
            case WorkspaceCallerKind.BackgroundProcessPoll when mode == SshAccessMode.ProcessPoll:
            {
                if (!SshWorkspaceTargetAccess.IsBackgroundPollAllowed(ctx.Target, ctx.Org, ctx.Room, ctx.OwnerIsActive))
                    throw new SandboxBadRequestException(MissingSshContextRefusal);
                return ctx.Target;
            }
            case WorkspaceCallerKind.LifecycleCleanup when mode == SshAccessMode.LifecycleCleanup:
                return ctx.Target;
            default:
                throw new SandboxBadRequestException(MissingSshContextRefusal);
        }
    }

    private Task<NodeWorkspaceCallResult> InvokeAsync(
        WorkspaceBinding binding,
        string tool,
        string argumentsJson,
        CancellationToken ct)
    {
        var scope = WorkspaceExecutionContext.Current;
        var request = BuildRequest(binding, tool, argumentsJson, scope);
        return nodeBridge.InvokeWorkspaceAsync(request, ct);
    }

    private static NodeWorkspaceCallRequest BuildRequest(
        WorkspaceBinding binding,
        string tool,
        string argumentsJson,
        WorkspaceExecutionScope? scope)
    {
        if (scope is null || scope.Kind == WorkspaceCallerKind.None)
            throw new SandboxBadRequestException(MissingContextRefusal);

        var requireDirect = binding.TargetKind == WorkspaceTargetKind.NodeDirect;
        return scope.Kind switch
        {
            WorkspaceCallerKind.Turn when scope.Turn is not null =>
                new NodeWorkspaceCallRequest(
                    binding.OrgId,
                    binding.OwnerPersonId,
                    binding.DeviceId,
                    binding.WorkspaceKey,
                    requireDirect,
                    tool,
                    argumentsJson,
                    Turn: scope.Turn,
                    ParentSubagentRunId: scope.ParentSubagentRunId,
                    DelegationDepth: scope.DelegationDepth),
            WorkspaceCallerKind.Viewer when scope.ViewerPersonId is { } viewerId =>
                new NodeWorkspaceCallRequest(
                    binding.OrgId,
                    binding.OwnerPersonId,
                    binding.DeviceId,
                    binding.WorkspaceKey,
                    requireDirect,
                    tool,
                    argumentsJson,
                    ViewerPersonId: viewerId),
            WorkspaceCallerKind.BackgroundProcessPoll =>
                new NodeWorkspaceCallRequest(
                    binding.OrgId,
                    binding.OwnerPersonId,
                    binding.DeviceId,
                    binding.WorkspaceKey,
                    requireDirect,
                    tool,
                    argumentsJson,
                    IsBackgroundProcessPoll: true),
            WorkspaceCallerKind.LifecycleCleanup =>
                new NodeWorkspaceCallRequest(
                    binding.OrgId,
                    binding.OwnerPersonId,
                    binding.DeviceId,
                    binding.WorkspaceKey,
                    requireDirect,
                    tool,
                    argumentsJson,
                    IsLifecycleCleanup: true),
            _ => throw new SandboxBadRequestException(MissingContextRefusal),
        };
    }

    private static WsTargetMode ToMode(WorkspaceTargetKind kind) => kind switch
    {
        WorkspaceTargetKind.NodeWorktree => WsTargetMode.Worktree,
        WorkspaceTargetKind.NodeClone => WsTargetMode.Clone,
        _ => WsTargetMode.Direct,
    };

    private static WsGitCheckpointMode ResolveCheckpointMode(WorkspaceBinding binding, string? checkpointId) =>
        !string.IsNullOrWhiteSpace(checkpointId) && binding.GitCheckpointMode == GitCheckpointMode.GitStash
            ? WsGitCheckpointMode.GitStash
            : WsGitCheckpointMode.Off;

    private static BackgroundProcessInfo ToProcessInfo(WsProcessInfoReply p) =>
        new(
            Id: p.ProcessId,
            Name: null,
            Command: p.Command,
            Pid: null,
            Status: p.Status,
            ExitCode: p.ExitCode,
            StartedAt: p.StartedAt,
            FinishedAt: p.ExitedAt);

    private static bool IsOfflineOrPaused(string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode))
            return false;
        return errorCode.Equals("device_offline", StringComparison.OrdinalIgnoreCase)
            || errorCode.Equals("DeviceOffline", StringComparison.OrdinalIgnoreCase)
            || errorCode.Equals("device_paused", StringComparison.OrdinalIgnoreCase)
            || errorCode.Equals("DevicePaused", StringComparison.OrdinalIgnoreCase)
            || errorCode.Equals("BridgeOffline", StringComparison.OrdinalIgnoreCase);
    }

    private static EditFileResult? TryMapEditFailure(NodeWorkspaceCallResult result)
    {
        var code = result.ErrorCode;
        if (string.IsNullOrWhiteSpace(code))
            return null;

        if (code.Equals(nameof(NodeToolErrorCode.NotFound), StringComparison.OrdinalIgnoreCase)
            || code.Equals(nameof(NodeToolErrorCode.NoMatch), StringComparison.OrdinalIgnoreCase))
            return new EditFileResult(EditFileOutcome.NotFound, 0, Error: result.ErrorMessage);

        if (code.Equals(nameof(NodeToolErrorCode.AmbiguousMatch), StringComparison.OrdinalIgnoreCase))
            return new EditFileResult(EditFileOutcome.MultipleMatches, 0, Error: result.ErrorMessage);

        if (code.Equals(nameof(NodeToolErrorCode.TooLarge), StringComparison.OrdinalIgnoreCase))
            return new EditFileResult(EditFileOutcome.TooLarge, 0, Error: result.ErrorMessage);

        if (code.Equals(nameof(NodeToolErrorCode.BinaryFile), StringComparison.OrdinalIgnoreCase))
            return new EditFileResult(EditFileOutcome.Binary, 0, Error: result.ErrorMessage);

        return null;
    }

    private static void EnsureOk(NodeWorkspaceCallResult result)
    {
        if (result.Ok)
            return;

        var code = result.ErrorCode ?? "";
        var message = string.IsNullOrWhiteSpace(result.ErrorMessage) ? null : result.ErrorMessage;

        if (code.Equals("device_paused", StringComparison.OrdinalIgnoreCase)
            || code.Equals("DevicePaused", StringComparison.OrdinalIgnoreCase))
            throw new SandboxUnavailableException(message ?? DefaultPausedMessage);

        if (IsOfflineOrPaused(code))
            throw new SandboxUnavailableException(message ?? DefaultOfflineMessage);

        if (code.Equals("not_implemented", StringComparison.OrdinalIgnoreCase)
            || code.Equals(nameof(NodeToolErrorCode.TimedOut), StringComparison.OrdinalIgnoreCase)
            || code.Equals("timed_out", StringComparison.OrdinalIgnoreCase)
            || code.Equals(nameof(NodeToolErrorCode.InternalError), StringComparison.OrdinalIgnoreCase))
            throw new SandboxUnavailableException(message ?? "The paired WSL device could not complete the request.");

        throw new SandboxBadRequestException(message ?? "The paired WSL device refused the request.");
    }

    private static T Deserialize<T>(
        string json,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        string toolName)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new SandboxUnavailableException($"The paired WSL device returned an empty response for {toolName}.");

        try
        {
            var value = JsonSerializer.Deserialize(json, typeInfo);
            if (value is null)
                throw new SandboxUnavailableException($"The paired WSL device returned an empty response for {toolName}.");
            return value;
        }
        catch (JsonException)
        {
            throw new SandboxUnavailableException($"The paired WSL device returned an invalid response for {toolName}.");
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
