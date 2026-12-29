using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Meshstead.Secrets;

/// <summary>Stored kind numbers never change (persisted in Marten JSONB).</summary>
public enum UserSecretKind
{
    Token = 0,
    Login = 1,
    SshKey = 2,
}

/// <summary>
/// A person's saved external credential metadata in Marten: holds no secret value (<see cref="SecretBlobId"/> points to the sealed
/// blob). Tokens inject one env var (<see cref="Name"/>); logins inject <c>{Name}_USERNAME</c> and <c>{Name}_PASSWORD</c>;
/// SSH keys are brokered out-of-VM via <c>SSH_AUTH_SOCK</c> (private key sealed in core memory; public key at <c>${Name}_FILE</c> and optional <c>{Name}_USERNAME</c>).
/// </summary>
public sealed class UserSecret
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid Owner { get; set; }
    public string Name { get; set; } = "";
    public UserSecretKind Kind { get; set; } = UserSecretKind.Token;
    public string Description { get; set; } = "";
    public string? Username { get; set; }
    public string? PublicKey { get; set; }
    public Guid SecretBlobId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<string> AllowedHosts { get; set; } = [];
    public bool AllowUrlSubstitution { get; set; }
    public bool AllowBodySubstitution { get; set; }
}

/// <summary>Non-secret index entry surfaced in an agent's private turn prompt so it knows which secret names exist.</summary>
public sealed record UserSecretIndexLine(
    string Name,
    UserSecretKind Kind,
    string Description,
    string? Username,
    IReadOnlyList<string> EnvVars,
    bool PreAuthorized = false,
    IReadOnlyList<string>? AllowedHosts = null);

/// <summary>Validation, canonicalization, and env-var expansion rules for <see cref="UserSecret"/> entries.</summary>
public static partial class UserSecretRules
{
    public const int MaxNameLength = 54;
    public const int MaxDescriptionLength = 200;
    public const int MaxUsernameLength = 200;
    public const int MaxValueBytes = 8_192;
    public const int MaxPerCommand = 16;
    public const int MaxPerPerson = 100;
    public const int MaxAllowedHosts = 16;
    public const string PlaceholderPrefix = "meshstead_sec_";

    public static bool TryNormalizeAllowedHosts(
        IReadOnlyList<string>? raw,
        UserSecretKind kind,
        out List<string> normalized,
        out string? error)
    {
        normalized = [];
        error = null;
        if (raw is null || raw.Count == 0)
            return true;

        var nonEmpty = new List<string>();
        foreach (var entry in raw)
        {
            if (!string.IsNullOrWhiteSpace(entry))
                nonEmpty.Add(entry);
        }
        if (nonEmpty.Count == 0)
            return true;

        if (kind == UserSecretKind.SshKey)
        {
            error = "Host pinning applies to token and login secrets (SSH keys are already brokered via the SSH agent).";
            return false;
        }

        if (nonEmpty.Count > MaxAllowedHosts)
        {
            error = $"At most {MaxAllowedHosts} allowed hosts can be pinned per secret.";
            return false;
        }

        if (!Meshstead.Orgs.WorkspaceNetworkAllowlist.TryNormalizeHosts(nonEmpty, out var patterns, out error))
            return false;

        normalized = [.. patterns.OrderBy(p => p, StringComparer.Ordinal)];
        return true;
    }

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{1,53}\z")]
    private static partial Regex ValidNameRegex();

    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal)
    {
        "PATH", "HOME", "USER", "LOGNAME", "SHELL", "PWD", "OLDPWD",
        "TMPDIR", "TERM", "LANG", "NODE_OPTIONS", "NODE_PATH",
        "BASH_ENV", "ENV", "IFS", "CDPATH",
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
    };

    private static readonly string[] ReservedPrefixes =
    [
        "LC_", "LD_", "GIT_", "MESHSTEAD_", "PYTHON", "SSH_", "SSL_", "CURL_",
    ];

    public static bool IsReservedEnvVar(string name)
    {
        if (ReservedNames.Contains(name)) return true;
        foreach (var prefix in ReservedPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static bool TryNormalizeName(string? raw, [NotNullWhen(true)] out string? normalized, out string? error)
    {
        normalized = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Enter a secret name (for example, PAPERLESS_TOKEN).";
            return false;
        }

        var candidate = raw.Trim().ToUpperInvariant();
        if (!ValidNameRegex().IsMatch(candidate))
        {
            error = $"Secret name \"{candidate}\" must be 2–{MaxNameLength} characters starting with a letter and using only A–Z, 0–9, and underscores.";
            return false;
        }

        if (IsReservedEnvVar(candidate))
        {
            error = $"Secret name \"{candidate}\" conflicts with a reserved system or proxy variable.";
            return false;
        }

        normalized = candidate;
        return true;
    }

    public static bool TryParseKind(string? raw, out UserSecretKind kind)
    {
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "token", StringComparison.OrdinalIgnoreCase))
        {
            kind = UserSecretKind.Token;
            return true;
        }
        if (string.Equals(raw.Trim(), "login", StringComparison.OrdinalIgnoreCase))
        {
            kind = UserSecretKind.Login;
            return true;
        }
        if (string.Equals(raw.Trim(), "ssh_key", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw.Trim(), "ssh-key", StringComparison.OrdinalIgnoreCase))
        {
            kind = UserSecretKind.SshKey;
            return true;
        }
        kind = default;
        return false;
    }

    public static string ToWireKind(UserSecretKind kind) => kind switch
    {
        UserSecretKind.Token => "token",
        UserSecretKind.Login => "login",
        UserSecretKind.SshKey => "ssh_key",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static IReadOnlyList<string> EnvVarsFor(string name, UserSecretKind kind) =>
        EnvVarsFor(name, kind, username: null);

    public static IReadOnlyList<string> EnvVarsFor(string name, UserSecretKind kind, string? username) => kind switch
    {
        UserSecretKind.Token => [name],
        UserSecretKind.Login => [$"{name}_USERNAME", $"{name}_PASSWORD"],
        UserSecretKind.SshKey => string.IsNullOrWhiteSpace(username)
            ? [$"{name}_FILE"]
            : [$"{name}_FILE", $"{name}_USERNAME"],
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static IEnumerable<(string Key, string Value)> BuildEnvironment(UserSecret secret, string secretValue)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(secretValue);
        if (secret.Kind == UserSecretKind.Login)
        {
            yield return ($"{secret.Name}_USERNAME", secret.Username ?? "");
            yield return ($"{secret.Name}_PASSWORD", secretValue);
            yield break;
        }
        if (secret.Kind == UserSecretKind.SshKey)
        {
            yield return (secret.Name, secretValue);
            if (!string.IsNullOrWhiteSpace(secret.Username))
                yield return ($"{secret.Name}_USERNAME", secret.Username);
            yield break;
        }
        yield return (secret.Name, secretValue);
    }
}
