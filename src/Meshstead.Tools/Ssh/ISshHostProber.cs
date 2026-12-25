using System.Net;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.WorkspaceBindings;

/// <summary>Result of a zero-credential TOFU <c>ssh-keyscan</c> host probe.</summary>
public sealed record SshHostProbeResult(
    string Host,
    int Port,
    string KeyType,
    string KeyBase64,
    string Fingerprint,
    bool IsInternalHost,
    IReadOnlyList<string> ResolvedAddresses);

/// <summary>Result of verifying authentication and remote <c>RootPath</c> existence on an SSH target.</summary>
public sealed record SshConnectionTestResult(
    bool Ok,
    string Message,
    DateTimeOffset? VerifiedAt);

/// <summary>Validated IP resolution used directly for <c>ssh</c> / <c>ssh-keyscan</c> dialing (zero TOCTOU).</summary>
public sealed record ResolvedSshAddress(
    string NormalizedHost,
    int Port,
    IPAddress DialAddress,
    bool IsInternalHost,
    IReadOnlyList<string> AllAddresses);

/// <summary>Authorization context loaded for an <see cref="SshWorkspaceTarget"/> binding on each routed sandbox call.</summary>
public sealed record SshWorkspaceTargetContext(
    SshWorkspaceTarget Target,
    Organization? Org,
    Room? Room,
    bool OwnerIsActive = true);

/// <summary>Network-guarded DNS resolution, TOFU host-key probing, and connection verification for SSH workspace targets.</summary>
public interface ISshHostProber
{
    Task<ResolvedSshAddress> ResolveAndCheckAsync(
        Guid orgId,
        string host,
        int port,
        bool isPersonal,
        bool allowSelfHost,
        IReadOnlyList<string>? pinnedAddresses,
        CancellationToken ct);

    Task<SshHostProbeResult> ProbeAsync(
        Guid orgId,
        string host,
        int port,
        bool isPersonal,
        bool allowSelfHost,
        CancellationToken ct);

    Task<SshConnectionTestResult> TestConnectionAsync(
        SshWorkspaceTarget target,
        string privateKeyPem,
        CancellationToken ct);
}

/// <summary>Agentless OpenSSH implementation of sandbox workspace operations for a verified <see cref="SshWorkspaceTarget"/>.</summary>
public interface ISshWorkspaceSandboxClient
{
    Task<RunResult> RunAsync(SshWorkspaceTarget target, WorkspaceBinding binding, RunRequest request, CancellationToken ct);
    Task<FileContent?> ReadFileAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, CancellationToken ct);
    Task<WriteFileResult> WriteFileAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, WriteFileRequest request, CancellationToken ct);
    Task<EditFileResult> EditFileAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, EditFileRequest request, CancellationToken ct);
    Task<FileListing?> ListAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, CancellationToken ct);
    Task<SearchFilesResult> SearchFilesAsync(SshWorkspaceTarget target, WorkspaceBinding binding, SearchFilesRequest request, CancellationToken ct);
    Task<SandboxExport?> ExportAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string path, long maxBytes, CancellationToken ct);
    Task<SandboxZip> ZipAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct);
    Task<WorkspaceUsage> UsageAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct);
    Task<SandboxStatus> StatusAsync(CancellationToken ct);
    Task<bool> RestoreAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string checkpoint, bool replaceCopy, CancellationToken ct);
    Task<StartProcessResult> StartProcessAsync(SshWorkspaceTarget target, WorkspaceBinding binding, StartProcessRequest request, CancellationToken ct);
    Task<ProcessListResult> ListProcessesAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct);
    Task<ProcessLogsResult?> GetProcessAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string id, int tailLines, CancellationToken ct);
    Task<bool> SendProcessInputAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string id, ProcessInputRequest request, CancellationToken ct);
    Task<BackgroundProcessInfo?> KillProcessAsync(SshWorkspaceTarget target, WorkspaceBinding binding, string id, CancellationToken ct);
    Task StopAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct);
    Task DeleteWorkspaceAsync(SshWorkspaceTarget target, WorkspaceBinding binding, CancellationToken ct);
    Task<Stream> OpenTcpAsync(SshWorkspaceTarget target, WorkspaceBinding binding, int port, CancellationToken ct);
}
