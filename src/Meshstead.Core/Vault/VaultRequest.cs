using System.Diagnostics.CodeAnalysis;
using System.Text;
using Marten.Schema;
using Meshstead.Secrets;

namespace Meshstead.Vault;

/// <summary>Stored status numbers never change (persisted in Marten JSONB).</summary>
public enum VaultRequestStatus
{
    Pending = 0,
    Submitted = 1,
    Cancelled = 2,
}

/// <summary>
/// Metadata for an inline credential request emitted into a chat thread.
/// NEVER stores plaintext secrets, usernames, passwords, or tokens — credentials are sealed directly
/// into <see cref="UserSecret"/> + <c>SecretBlob</c> upon submission.
/// </summary>
public sealed class VaultRequest
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid TurnId { get; set; }
    public string Agent { get; set; } = "";
    public Guid TargetPersonId { get; set; }
    public List<Guid> Audience { get; set; } = [];
    public string ServiceName { get; set; } = "";
    public string? Description { get; set; }
    public List<string> AllowedOrigins { get; set; } = [];
    public List<string> Fields { get; set; } = [];
    public string SecretName { get; set; } = "";
    public VaultRequestStatus Status { get; set; } = VaultRequestStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public Guid? DecidedBy { get; set; }

    /// <summary>Marten optimistic concurrency version so concurrent submit and cancel calls cannot both win.</summary>
    [Version]
    public Guid Version { get; set; }
}

/// <summary>Validation and normalization rules for <see cref="VaultRequest"/> creation and submission.</summary>
public static class VaultRequestRules
{
    public const int MaxServiceNameLength = 100;
    public const int MaxDescriptionLength = 200;
    public const int MaxAllowedOrigins = 10;
    public const int MaxPendingPerThread = 20;

    public const string FieldUsername = "username";
    public const string FieldPassword = "password";
    public const string FieldToken = "token";

    public static readonly IReadOnlySet<string> AllowedFields =
        new HashSet<string>(StringComparer.Ordinal) { FieldUsername, FieldPassword, FieldToken };

    public static string ToWireStatus(VaultRequestStatus status) => status switch
    {
        VaultRequestStatus.Pending => "pending",
        VaultRequestStatus.Submitted => "submitted",
        VaultRequestStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static bool TryNormalizeServiceName(string? raw, [NotNullWhen(true)] out string? serviceName, out string? error)
    {
        serviceName = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter a service name (for example, DirectAdmin or GitHub).";
            return false;
        }
        var trimmed = raw.Trim();
        if (trimmed.Length > MaxServiceNameLength)
        {
            error = $"Service name must be at most {MaxServiceNameLength} characters.";
            return false;
        }
        serviceName = trimmed;
        return true;
    }

    public static bool TryNormalizeFields(IReadOnlyList<string>? raw, out List<string> fields, out string? error)
    {
        fields = [];
        error = null;
        if (raw is null || raw.Count == 0)
        {
            fields.Add(FieldUsername);
            fields.Add(FieldPassword);
            return true;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            var normalized = (item ?? "").Trim().ToLowerInvariant();
            if (!AllowedFields.Contains(normalized))
            {
                error = $"Unsupported vault field \"{item}\". Supported fields are username, password, and token.";
                fields = [];
                return false;
            }
            if (seen.Add(normalized))
                fields.Add(normalized);
        }

        if (fields.Contains(FieldToken) && (fields.Contains(FieldUsername) || fields.Contains(FieldPassword)))
        {
            error = "Cannot combine \"token\" with \"username\" or \"password\" in one vault request.";
            fields = [];
            return false;
        }

        if (!fields.Contains(FieldPassword) && !fields.Contains(FieldToken))
        {
            error = "Vault requests must include at least \"password\" or \"token\" (cannot request \"username\" alone).";
            fields = [];
            return false;
        }

        return true;
    }

    public static bool TryResolveSecretName(string? rawSecretName, string serviceName, [NotNullWhen(true)] out string? normalized, out string? error)
    {
        if (!string.IsNullOrWhiteSpace(rawSecretName))
            return UserSecretRules.TryNormalizeName(rawSecretName, out normalized, out error);

        var sb = new StringBuilder(UserSecretRules.MaxNameLength);
        var lastUnderscore = true;
        foreach (var c in serviceName.Trim().ToUpperInvariant())
        {
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                sb.Append(c);
                lastUnderscore = false;
            }
            else if (!lastUnderscore)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
        }

        var candidate = sb.ToString().Trim('_');
        if (candidate.Length == 0 || !char.IsAsciiLetterUpper(candidate[0]))
            candidate = candidate.Length == 0 ? "VAULT_CREDENTIAL" : "VAULT_" + candidate;
        if (candidate.Length < 2)
            candidate += "_VAULT";
        if (candidate.Length > UserSecretRules.MaxNameLength)
            candidate = candidate[..UserSecretRules.MaxNameLength].TrimEnd('_');
        if (UserSecretRules.IsReservedEnvVar(candidate))
            candidate = candidate.Length + 6 <= UserSecretRules.MaxNameLength
                ? candidate + "_VAULT"
                : candidate[..(UserSecretRules.MaxNameLength - 6)] + "_VAULT";

        return UserSecretRules.TryNormalizeName(candidate, out normalized, out error);
    }

    public static UserSecretKind ResolveSecretKind(IReadOnlyList<string> fields, string? username)
    {
        if (fields.Contains(FieldToken, StringComparer.Ordinal))
            return UserSecretKind.Token;
        return string.IsNullOrWhiteSpace(username) ? UserSecretKind.Token : UserSecretKind.Login;
    }
}
