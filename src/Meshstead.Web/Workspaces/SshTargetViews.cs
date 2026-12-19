using Meshstead.Devices;
using Meshstead.Web.Devices;
using Meshstead.WorkspaceBindings;

namespace Meshstead.Web.WorkspaceBindings;

public sealed record ProbeSshTargetRequest(
    string Host,
    int? Port = null,
    bool AllowSelfHost = false);

public sealed record ProbePersonalSshTargetRequest(
    string Host,
    int? Port = null);

public sealed record SshHostProbeView(
    string Host,
    int Port,
    string KeyType,
    string KeyBase64,
    string Fingerprint,
    bool IsInternalHost,
    IReadOnlyList<string> ResolvedAddresses)
{
    public static SshHostProbeView From(SshHostProbeResult r) =>
        new(r.Host, r.Port, r.KeyType, r.KeyBase64, r.Fingerprint, r.IsInternalHost, r.ResolvedAddresses);
}

public sealed record AdminSshTargetView(
    Guid Id,
    string Name,
    string Host,
    int Port,
    string Username,
    string RootPath,
    string PublicKeyLine,
    string PinnedHostKeyType,
    string PinnedHostKeyFingerprint,
    bool IsInternalHost,
    bool AllowSelfHost,
    WorkspaceHostScopeView Scope,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastVerifiedAt)
{
    public static AdminSshTargetView From(SshWorkspaceTarget t) =>
        new(
            t.Id,
            t.Name,
            t.Host,
            t.Port,
            t.Username,
            t.RootPath,
            t.PublicKeyLine,
            t.PinnedHostKeyType,
            t.PinnedHostKeyFingerprint,
            t.IsInternalHost,
            t.AllowSelfHost,
            WorkspaceHostScopeView.From(t.HostScope),
            t.CreatedAt,
            t.UpdatedAt,
            t.LastVerifiedAt);
}

public sealed record PersonalSshTargetView(
    Guid Id,
    string Name,
    string Host,
    int Port,
    string Username,
    string RootPath,
    string PublicKeyLine,
    string PinnedHostKeyType,
    string PinnedHostKeyFingerprint,
    bool IsInternalHost,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastVerifiedAt)
{
    public static PersonalSshTargetView From(SshWorkspaceTarget t) =>
        new(
            t.Id,
            t.Name,
            t.Host,
            t.Port,
            t.Username,
            t.RootPath,
            t.PublicKeyLine,
            t.PinnedHostKeyType,
            t.PinnedHostKeyFingerprint,
            t.IsInternalHost,
            t.CreatedAt,
            t.UpdatedAt,
            t.LastVerifiedAt);
}

public sealed record AdminSshTargetsResponse(
    bool AllowSshWorkspaces,
    bool AllowPersonalSshWorkspaces,
    IReadOnlyList<AdminSshTargetView> Targets);

public sealed record PersonalSshTargetsResponse(
    bool AllowSshWorkspaces,
    bool AllowPersonalSshWorkspaces,
    IReadOnlyList<PersonalSshTargetView> Targets);

public sealed record CreateAdminSshTargetRequest(
    string Name,
    string Host,
    int Port,
    string Username,
    string RootPath,
    bool GenerateKey,
    string? PrivateKeyPem,
    string PinnedHostKeyType,
    string PinnedHostKeyBase64,
    bool AllowSelfHost = false,
    WorkspaceHostScopeInput? Scope = null);

public sealed record CreatePersonalSshTargetRequest(
    string Name,
    string Host,
    int Port,
    string Username,
    string RootPath,
    bool GenerateKey,
    string? PrivateKeyPem,
    string PinnedHostKeyType,
    string PinnedHostKeyBase64);

public sealed record SshTargetTestView(
    bool Ok,
    string Message,
    DateTimeOffset? VerifiedAt)
{
    public static SshTargetTestView From(SshConnectionTestResult r) =>
        new(r.Ok, r.Message, r.VerifiedAt);
}
