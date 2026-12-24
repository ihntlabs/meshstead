using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Meshstead.NodeProtocol;

/// <summary>
/// Environment and path protection posture for direct/worktree WSL workspaces on <c>meshstead-node</c>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<NodeWorkspacePosture>))]
public enum NodeWorkspacePosture
{
    /// <summary>Minimal OS env; blocks <c>~/.config/meshstead-node</c>, <c>~/.ssh</c>, <c>~/.gnupg</c>, <c>~/.aws</c>, <c>~/.kube</c>.</summary>
    Scrubbed = 0,

    /// <summary>Scrubbed + allowlisted SDK env vars (and <c>SSH_AUTH_SOCK</c> only when opted in), still blocking secret-named vars and credential dirs.</summary>
    DevToolchain = 1,

    /// <summary>Inherits user env except permanently hard-blocked <c>MESHSTEAD_NODE_*</c> vars; still unconditionally blocks <c>~/.config/meshstead-node</c>.</summary>
    Unconfined = 2,
}

/// <summary>Target mode for a node workspace tool invocation.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WsTargetMode>))]
public enum WsTargetMode
{
    Direct = 0,
    Worktree = 1,
    Clone = 2,
}

/// <summary>Git checkpoint mode requested on mutating workspace calls.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WsGitCheckpointMode>))]
public enum WsGitCheckpointMode
{
    Off = 0,
    GitStash = 1,
}

/// <summary>Local workspace root entry stored in <c>policy.json</c> on <c>meshstead-node</c>.</summary>
public sealed record NodeWorkspaceRootConfig(string Alias, string Path);

/// <summary>
/// Privacy-preserving workspace root advertisement sent in <see cref="NodeHello"/>.
/// Never carries raw host filesystem paths.
/// </summary>
public sealed record NodeAdvertisedWorkspaceRoot(string Alias, bool IsGitRepo, string DisplayLeaf);

/// <summary>Validates and normalizes workspace root aliases (<c>^[a-z0-9][a-z0-9._-]{0,39}$</c>).</summary>
public static partial class NodeWorkspaceAlias
{
    public const int MaxLength = 40;

    public static bool TryNormalize(string? raw, out string alias)
    {
        alias = "";
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var normalized = raw.Trim().ToLowerInvariant();
        if (!AliasRegex().IsMatch(normalized))
            return false;

        alias = normalized;
        return true;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex AliasRegex();
}

/// <summary>Wire tool names for <c>RoutingSandboxClient</c> calls dispatched to <c>NodeWorkspaceExecutor</c>.</summary>
public static class NodeWorkspaceToolNames
{
    public const string Run = "ws_run";
    public const string ReadFile = "ws_read_file";
    public const string WriteFile = "ws_write_file";
    public const string EditFile = "ws_edit_file";
    public const string List = "ws_list";
    public const string SearchFiles = "ws_search_files";
    public const string ExportFile = "ws_export_file";
    public const string Usage = "ws_usage";
    public const string ProcessStart = "ws_process_start";
    public const string ProcessList = "ws_process_list";
    public const string ProcessGet = "ws_process_get";
    public const string ProcessInput = "ws_process_input";
    public const string ProcessKill = "ws_process_kill";
    public const string ProcessStopWorkspace = "ws_process_stop_workspace";
    public const string WorktreeRemove = "ws_worktree_remove";
    public const string CloneRemove = "ws_clone_remove";
    public const string GitCheckpoint = "ws_git_checkpoint";

    public static readonly string[] All =
    [
        Run,
        ReadFile,
        WriteFile,
        EditFile,
        List,
        SearchFiles,
        ExportFile,
        Usage,
        ProcessStart,
        ProcessList,
        ProcessGet,
        ProcessInput,
        ProcessKill,
        ProcessStopWorkspace,
        WorktreeRemove,
        CloneRemove,
        GitCheckpoint,
    ];

    public static bool IsWorkspaceTool(string? tool) => tool is
        Run or
        ReadFile or
        WriteFile or
        EditFile or
        List or
        SearchFiles or
        ExportFile or
        Usage or
        ProcessStart or
        ProcessList or
        ProcessGet or
        ProcessInput or
        ProcessKill or
        ProcessStopWorkspace or
        WorktreeRemove or
        CloneRemove or
        GitCheckpoint;
}

public sealed record WsFileEdit(string OldText, string NewText, bool ReplaceAll = false);

public sealed record WsFileEntry(string Name, string Kind, long Size);

public sealed record WsSearchMatch(string Path, int Line, string Text);

public sealed record WsRunArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string Command,
    string? Stdin,
    int TimeoutSeconds,
    string? WorktreeBranch = null,
    string? CheckpointId = null,
    WsGitCheckpointMode CheckpointMode = WsGitCheckpointMode.Off);

public sealed record WsRunReply(
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    bool OutputCut,
    bool CheckpointCreated);

public sealed record WsReadFileArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string Path,
    string? WorktreeBranch = null);

public sealed record WsReadFileReply(
    bool Found,
    string Text,
    long Size,
    bool Cut,
    bool Binary);

public sealed record WsWriteFileArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string Path,
    string Text,
    string? WorktreeBranch = null,
    string? CheckpointId = null,
    WsGitCheckpointMode CheckpointMode = WsGitCheckpointMode.Off);

public sealed record WsWriteFileReply(bool CheckpointCreated);

public sealed record WsEditFileArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string Path,
    IReadOnlyList<WsFileEdit> Edits,
    string? WorktreeBranch = null,
    string? CheckpointId = null,
    WsGitCheckpointMode CheckpointMode = WsGitCheckpointMode.Off);

public sealed record WsEditFileReply(int ReplacementsApplied, bool CheckpointCreated);

public sealed record WsListArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string Path,
    string? WorktreeBranch = null);

public sealed record WsListReply(bool Found, IReadOnlyList<WsFileEntry> Entries, bool Cut);

public sealed record WsSearchFilesArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string Pattern,
    string? Path = null,
    string? IncludeGlob = null,
    bool CaseSensitive = false,
    bool FixedStrings = false,
    int MaxResults = 100,
    string? WorktreeBranch = null);

public sealed record WsSearchFilesReply(IReadOnlyList<WsSearchMatch> Matches, bool Truncated);

public sealed record WsExportFileArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string Path,
    long MaxBytes,
    string? WorktreeBranch = null);

public sealed record WsExportFileReply(bool Found, long Size, bool TooLarge);

public sealed record WsUsageArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string? WorktreeBranch = null);

public sealed record WsUsageReply(long Files, long Bytes, bool Cut);

public sealed record WsProcessStartArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string Command,
    string? WorkingDirectory = null,
    string? WorktreeBranch = null);

public sealed record WsProcessInfoReply(
    string ProcessId,
    string Command,
    string WorkingDirectory,
    string Status,
    int? ExitCode,
    DateTimeOffset StartedAt,
    DateTimeOffset? ExitedAt);

public sealed record WsProcessListArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string? WorktreeBranch = null);

public sealed record WsProcessListReply(IReadOnlyList<WsProcessInfoReply> Processes);

public sealed record WsProcessGetArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string ProcessId,
    int TailLines = 100,
    string? WorktreeBranch = null);

public sealed record WsProcessGetReply(
    bool Found,
    WsProcessInfoReply? Process,
    string Stdout,
    string Stderr,
    bool Truncated);

public sealed record WsProcessInputArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string ProcessId,
    string Data,
    bool CloseStdin = false,
    string? WorktreeBranch = null);

public sealed record WsProcessInputReply(bool Accepted);

public sealed record WsProcessKillArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string ProcessId,
    string? WorktreeBranch = null);

public sealed record WsProcessKillReply(bool Stopped);

public sealed record WsProcessStopWorkspaceArgs(string WorkspaceKey);

public sealed record WsProcessStopWorkspaceReply(int StoppedCount);

public sealed record WsWorktreeRemoveArgs(string WorkspaceKey, string RootAlias);

public sealed record WsWorktreeRemoveReply(bool Removed);

public sealed record WsCloneRemoveArgs(string WorkspaceKey, string RootAlias);

public sealed record WsCloneRemoveReply(bool Removed);

public sealed record WsGitCheckpointArgs(
    string WorkspaceKey,
    string RootAlias,
    WsTargetMode Mode,
    string CheckpointId,
    string? WorktreeBranch = null);

public sealed record WsGitCheckpointReply(bool Created, string? CommitSha);
