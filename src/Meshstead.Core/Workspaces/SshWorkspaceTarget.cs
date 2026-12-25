using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Marten.Schema;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Persisted agentless <c>ssh://</c> workspace target bound to either a single member's Private 1:1 rooms
/// (<see cref="OwnerPersonId"/> populated) or scoped shared organization rooms (<see cref="OwnerPersonId"/> null).
/// The private key is never stored on this document; it is sealed inside <c>SecretBlob</c> referenced by <see cref="SecretBlobId"/>.
/// Read only through <c>SshWorkspaceTargetStore</c>.
/// </summary>
public sealed partial class SshWorkspaceTarget
{
    public const int MaxNameLength = 80;
    public const int MaxUsernameLength = 64;
    public const int MaxRootPathLength = 512;
    public const string DefaultKeyAlias = "meshstead-ssh-target";

    private static readonly HashSet<string> AllowedHostKeyTypes = new(StringComparer.Ordinal)
    {
        "ssh-ed25519",
        "ecdsa-sha2-nistp256",
        "ecdsa-sha2-nistp384",
        "ecdsa-sha2-nistp521",
        "ssh-rsa",
    };

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    /// <summary>Null for org-shared SSH targets; set to the owning <see cref="Person.Id"/> for personal targets.</summary>
    public Guid? OwnerPersonId { get; set; }
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "";
    public string RootPath { get; set; } = "";
    public Guid SecretBlobId { get; set; }
    public string PublicKeyLine { get; set; } = "";
    public string PinnedHostKeyType { get; set; } = "";
    public string PinnedHostKeyBase64 { get; set; } = "";
    public string PinnedHostKeyFingerprint { get; set; } = "";
    public bool IsInternalHost { get; set; }
    public bool AllowSelfHost { get; set; }
    public List<string> PinnedAddresses { get; set; } = [];
    public WorkspaceHostScope? HostScope { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastVerifiedAt { get; set; }

    [Version]
    public Guid Version { get; set; }

    public bool IsPersonal => OwnerPersonId is not null;

    /// <summary>Compact display label (<c>user@host:leaf</c>) safe to show in workspace pickers.</summary>
    public string DisplayHost
    {
        get
        {
            var leaf = RootPath.TrimEnd('/');
            var slash = leaf.LastIndexOf('/');
            var suffix = slash >= 0 && slash < leaf.Length - 1 ? leaf[(slash + 1)..] : leaf;
            return Port == 22 ? $"{Username}@{Host}:{suffix}" : $"{Username}@{Host}:{Port}:{suffix}";
        }
    }

    [GeneratedRegex(@"^[a-zA-Z0-9._-]{1,64}\z")]
    private static partial Regex UsernameRegex();

    [GeneratedRegex(@"^/[a-zA-Z0-9._/-]{1,512}\z")]
    private static partial Regex RootPathRegex();

    public static bool IsValidUsername(string? username) =>
        !string.IsNullOrEmpty(username)
        && username[0] != '-'
        && UsernameRegex().IsMatch(username);

    public static bool TryValidateUsername(string? raw, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        var trimmed = raw?.Trim() ?? "";
        if (!IsValidUsername(trimmed))
        {
            error = "Username must be 1–64 characters (letters, digits, '.', '_', '-') and must not start with '-'.";
            return false;
        }
        normalized = trimmed;
        return true;
    }

    public static bool IsValidPort(int port) => port is >= 1 and <= 65535;

    public static bool TryNormalizeHost(string? raw, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Host is required.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '@' or '/' or '\\' or ':' or '?' or '#' or ';'))
        {
            error = "Host must be a bare hostname or IPv4 address without user@, port, path, or whitespace.";
            return false;
        }

        trimmed = trimmed.TrimEnd('.');
        if (string.IsNullOrEmpty(trimmed) || trimmed[0] == '-')
        {
            error = "Host must not be empty or start with '-'.";
            return false;
        }

        if (trimmed.Length > 253)
        {
            error = "Host must be 253 characters or fewer.";
            return false;
        }

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                error = "Only DNS hostnames and IPv4 addresses are supported.";
                return false;
            }
            var canonical = ip.ToString();
            if (canonical[0] == '-' || canonical.Contains(':'))
            {
                error = "Invalid host address.";
                return false;
            }
            normalized = canonical;
            return true;
        }

        string ascii;
        try
        {
            ascii = new IdnMapping().GetAscii(trimmed).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            error = "Host is not a valid hostname.";
            return false;
        }

        if (ascii.Length == 0 || ascii.Length > 253 || ascii[0] == '-'
            || ascii.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
        {
            error = "Host contains invalid characters.";
            return false;
        }

        if (ascii.Split('.').Any(label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-'))
        {
            error = "Host contains an invalid DNS label.";
            return false;
        }

        normalized = ascii;
        return true;
    }

    public static bool IsValidHost(string? host) => TryNormalizeHost(host, out _, out _);

    public static bool TryNormalizeRootPath(string? raw, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        var trimmed = raw?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "Root path is required.";
            return false;
        }

        if (trimmed.Any(char.IsControl))
        {
            error = "Root path must not contain control characters.";
            return false;
        }

        if (!trimmed.StartsWith('/'))
        {
            error = "Root path must be an absolute path starting with '/'.";
            return false;
        }

        trimmed = trimmed.TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "Root path cannot be bare '/'. Choose a dedicated project directory.";
            return false;
        }

        if (!RootPathRegex().IsMatch(trimmed))
        {
            error = "Root path must be 2–513 characters using only letters, digits, '.', '_', '-', and '/'.";
            return false;
        }

        if (trimmed.Contains("//", StringComparison.Ordinal))
        {
            error = "Root path must not contain empty path segments ('//').";
            return false;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            error = "Root path must not contain '.' or '..' segments.";
            return false;
        }

        normalized = trimmed;
        return true;
    }

    public static bool IsValidRootPath(string? path) => TryNormalizeRootPath(path, out _, out _);

    public static bool TryNormalizeName(string? raw, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        var trimmed = raw?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
        {
            error = "Target name is required.";
            return false;
        }
        if (trimmed.Length > MaxNameLength)
        {
            error = $"Target name must be {MaxNameLength} characters or fewer.";
            return false;
        }
        if (trimmed.Any(char.IsControl))
        {
            error = "Target name must not contain control characters.";
            return false;
        }
        normalized = trimmed;
        return true;
    }

    /// <summary>Validates a workspace-relative path, rejecting absolute paths, backslashes, NUL bytes, and <c>..</c> traversal.</summary>
    public static bool TryNormalizeRelativePath(string? raw, bool allowRoot, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        if (raw is null)
        {
            if (allowRoot)
            {
                normalized = ".";
                return true;
            }
            error = "Path is required.";
            return false;
        }

        if (raw.IndexOf('\0') >= 0 || raw.IndexOf('\\') >= 0)
        {
            error = "Path contains invalid characters.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed is "" or ".")
        {
            if (allowRoot)
            {
                normalized = ".";
                return true;
            }
            error = "Path must refer to a file inside the workspace.";
            return false;
        }

        if (trimmed.StartsWith('/'))
        {
            error = "Path must be relative to the workspace root.";
            return false;
        }

        if (trimmed.StartsWith("./", StringComparison.Ordinal))
            trimmed = trimmed[2..];

        trimmed = trimmed.TrimEnd('/');
        if (trimmed is "" or ".")
        {
            if (allowRoot)
            {
                normalized = ".";
                return true;
            }
            error = "Path must refer to a file inside the workspace.";
            return false;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            error = "Path must not contain '.' or '..' traversal segments.";
            return false;
        }

        normalized = string.Join('/', segments);
        return true;
    }

    public static bool IsAllowedHostKeyType(string? keyType) =>
        keyType is not null && AllowedHostKeyTypes.Contains(keyType);

    public static string ComputeHostKeyFingerprint(string keyBase64)
    {
        var raw = Convert.FromBase64String(keyBase64);
        var hash = SHA256.HashData(raw);
        return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
    }

    public static bool TryValidateHostKey(string? keyType, string? keyBase64, out string fingerprint, out string? error)
    {
        fingerprint = "";
        error = null;
        if (!IsAllowedHostKeyType(keyType))
        {
            error = "Unsupported SSH host key type. Expected ssh-ed25519, ecdsa-sha2-nistp256/384/521, or ssh-rsa.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(keyBase64) || keyBase64.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            error = "Pinned SSH host key must be a valid single-line Base64 blob.";
            return false;
        }

        try
        {
            var decoded = Convert.FromBase64String(keyBase64);
            if (decoded.Length < 16 || decoded.Length > 16_384)
            {
                error = "Pinned SSH host key has an invalid length.";
                return false;
            }
            var hash = SHA256.HashData(decoded);
            fingerprint = "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
            return true;
        }
        catch (FormatException)
        {
            error = "Pinned SSH host key is not valid Base64.";
            return false;
        }
    }
}

/// <summary>
/// Single source of truth for Wall-1 scope and turn authorization on <see cref="SshWorkspaceTarget"/> instances,
/// shared by <c>RoutingSandboxClient</c> and Web workspace-binding endpoints.
/// </summary>
public static class SshWorkspaceTargetAccess
{
    public const string DisabledRefusal =
        "SSH remote workspaces are disabled for this organization.";

    public const string PersonalDisabledRefusal =
        "Personal SSH remote workspaces are disabled for this organization.";

    public const string PrivateRoomRefusal =
        "Organization SSH targets only serve shared rooms (never private 1-on-1 chats).";

    public const string SharedRoomRefusal =
        "Personal SSH targets only serve your private 1-on-1 chats (never shared rooms).";

    public const string OwnerOnlyRefusal =
        "This personal SSH target can only be accessed by its owner.";

    public const string InteractiveOnlyRefusal =
        "Personal SSH targets are only available during direct interactive human turns (not scheduled jobs, board cards, or subagents).";

    public const string RoomNotAllowedRefusal =
        "This room is not in the selected scope for this SSH target.";

    public const string TargetNotFoundRefusal =
        "The bound SSH workspace target no longer exists.";

    public static bool IsTurnAllowed(
        SshWorkspaceTarget target,
        Organization? org,
        TurnContext ctx,
        Room? room,
        bool ownerIsActive = true,
        Guid? boardId = null,
        Guid? parentSubagentRunId = null,
        int delegationDepth = 0)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(ctx);

        if (org is not { AllowSshWorkspaces: true } || target.OrgId != ctx.Org.Value)
            return false;

        if (target.OwnerPersonId is { } ownerId)
        {
            if (!org.AllowPersonalSshWorkspaces || !ownerIsActive)
                return false;

            if (room is not { Kind: RoomKind.Private, Archived: false, Gone: false, DeletingAt: null }
                || room.OrgId != ctx.Org.Value
                || room.Id != ctx.Room.Value
                || !room.HasMember(new PersonId(ownerId))
                || ctx.Speaker.Value != ownerId)
            {
                return false;
            }

            if (room.Id != Room.PrivateRoomId(new PersonId(ownerId), ctx.Agent))
                return false;

            // Direct interactive human turn only — never background jobs, board cards, or subagents.
            if (Initiators.ByJob(ctx.InitiatedBy)
                || Initiators.ByBoardCard(ctx.InitiatedBy)
                || parentSubagentRunId is not null
                || delegationDepth > 0
                || ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Subagent))
            {
                return false;
            }

            return true;
        }

        if (room is null || room.Id != ctx.Room.Value)
            return false;

        return WorkspaceHostAccess.IsTurnAllowed(ctx, room, target.HostScope, boardId, parentSubagentRunId, delegationDepth);
    }

    public static bool IsViewerAllowed(
        SshWorkspaceTarget target,
        Organization? org,
        Guid viewerPersonId,
        Room? room,
        bool ownerIsActive = true)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (org is not { AllowSshWorkspaces: true }
            || room is not { Archived: false, Gone: false, DeletingAt: null }
            || room.OrgId != target.OrgId)
        {
            return false;
        }

        if (target.OwnerPersonId is { } ownerId)
        {
            return org.AllowPersonalSshWorkspaces
                && ownerIsActive
                && room.Kind == RoomKind.Private
                && viewerPersonId == ownerId
                && room.HasMember(new PersonId(ownerId));
        }

        return room.Kind != RoomKind.Private
            && room.HasMember(new PersonId(viewerPersonId))
            && WorkspaceHostAccess.IsRoomAllowed(room.Id, target.HostScope);
    }

    public static bool IsBackgroundPollAllowed(
        SshWorkspaceTarget target,
        Organization? org,
        Room? room,
        bool ownerIsActive = true)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (org is not { AllowSshWorkspaces: true }
            || room is not { Archived: false, Gone: false, DeletingAt: null }
            || room.OrgId != target.OrgId)
        {
            return false;
        }

        if (target.OwnerPersonId is not null)
            return org.AllowPersonalSshWorkspaces && ownerIsActive && room.Kind == RoomKind.Private;

        return room.Kind != RoomKind.Private
            && WorkspaceHostAccess.IsRoomAllowed(room.Id, target.HostScope);
    }

    public static string? RefusalReasonForTurn(
        SshWorkspaceTarget target,
        Organization? org,
        TurnContext ctx,
        Room? room,
        bool ownerIsActive = true,
        Guid? boardId = null,
        Guid? parentSubagentRunId = null,
        int delegationDepth = 0)
    {
        if (org is not { AllowSshWorkspaces: true })
            return DisabledRefusal;

        if (target.OrgId != ctx.Org.Value)
            return TargetNotFoundRefusal;

        if (target.OwnerPersonId is { } ownerId)
        {
            if (!org.AllowPersonalSshWorkspaces)
                return PersonalDisabledRefusal;
            if (!ownerIsActive || ctx.Speaker.Value != ownerId)
                return OwnerOnlyRefusal;
            if (room is not { Kind: RoomKind.Private, Archived: false, Gone: false, DeletingAt: null }
                || room.OrgId != ctx.Org.Value
                || room.Id != ctx.Room.Value
                || !room.HasMember(new PersonId(ownerId))
                || room.Id != Room.PrivateRoomId(new PersonId(ownerId), ctx.Agent))
            {
                return SharedRoomRefusal;
            }
            if (Initiators.ByJob(ctx.InitiatedBy)
                || Initiators.ByBoardCard(ctx.InitiatedBy)
                || parentSubagentRunId is not null
                || delegationDepth > 0
                || ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Subagent))
            {
                return InteractiveOnlyRefusal;
            }
            return null;
        }

        if (room is { Kind: RoomKind.Private })
            return PrivateRoomRefusal;

        if (room is null || room.Id != ctx.Room.Value)
            return RoomNotAllowedRefusal;

        if (!WorkspaceHostAccess.IsTurnAllowed(ctx, room, target.HostScope, boardId, parentSubagentRunId, delegationDepth))
            return RoomNotAllowedRefusal;

        return null;
    }
}
