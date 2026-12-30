using System.Collections.Frozen;
using System.Text;
using Meshstead.Identity;

namespace Meshstead.Web.Auth;

/// <summary>
/// The rules for a sign-in name and a password, and the titles of the problem details that report a broken rule.
/// They live in one place so every password route answers the same words and the tests can name them.
/// </summary>
public static class SignInRules
{
    public const string SignInFailedTitle = "That name and password don't match.";
    public const string NameRuleTitle = "A sign-in name is 3 to 32 letters, digits, dots, dashes or underscores, starting with a letter or digit.";
    public const string NameTakenTitle = "That name is taken; try another.";
    public const string PasswordLengthTitle = "A password is 10 to 128 characters.";
    public const string PasswordCommonTitle = "That password is too common; choose another.";
    public const string PasswordIsNameTitle = "Your password can't be your sign-in name.";
    public const string WrongCurrentTitle = "That isn't your current password.";
    public const string NotRecentTitle = "Sign in again first, then add a password.";
    public const string AlreadyHasPasswordTitle = "You already have a password; change it instead.";
    public const string TooManyTitle = "Too many tries; wait a minute.";
    public const string SsoOnlyTitle = "Local sign-in is disabled; use single sign-on.";
    public const string NotRecentReverifyTitle = "Verify your identity again before making this change.";
    public const string PasskeyNameRuleTitle = "A passkey name is 1 to 64 characters with no control characters.";
    public const string LastSignInMethodTitle = "Keep at least one sign-in method on your account.";
    public const string CannotRevokeCurrentSessionTitle = "Use sign out to end your current session.";
    public const string PasskeyWrongAccountTitle = "That passkey belongs to another account.";
    public const string NoPasskeysTitle = "No passkeys are registered on this account.";
    public const string ConcurrencyConflictTitle = "Your sign-in methods changed; refresh and try again.";
    public const string TotpVerifyFailedTitle = "That verification code isn't valid, or your sign-in session expired.";
    public const string InviteRequiresTotpPasswordResetTitle = "This account uses two-factor authentication. Set a new password to continue, or ask an admin to reset two-factor authentication.";
    public const string TotpRequiresPasswordTitle = "Set a password before enabling two-factor authentication.";
    public const string TotpAlreadyEnabledTitle = "Two-factor authentication is already enabled.";
    public const string TotpNotEnabledTitle = "Two-factor authentication isn't enabled.";
    public const string TotpSetupExpiredTitle = "Your two-factor setup expired. Start again to scan a new code.";
    public const string InvalidTotpCodeTitle = "That verification code isn't valid.";
    public const string TotpCodeJustUsedTitle = "That code was just used. Wait for the next code from your authenticator app.";
    public const string InvalidTotpOrRecoveryCodeTitle = "That verification or recovery code isn't valid.";
    public const string AdminSelfResetTotpTitle = "You can't reset your own two-factor authentication here.";
    public const string AdminMemberTotpNotEnabledTitle = "This member doesn't have two-factor authentication enabled.";

    private const int MinName = 3;
    private const int MaxName = 32;
    private const int MinPassword = 10;
    private const int MaxPassword = 128;
    private const int MaxPasskeyName = 64;

    private static readonly Lazy<FrozenSet<string>> Common = new(LoadCommon);

    /// <summary>Trims and lower-cases a typed name: the form it is stored and looked up in.</summary>
    public static string Normalize(string name) => name.Trim().ToLowerInvariant();

    /// <summary>
    /// Null when the name, once normalized, is 3 to 32 of a-z, 0-9, dot, dash and underscore, starts with a letter or digit,
    /// and is not 32 hex digits (that shape is the placeholder name of a login that never chose one).
    /// </summary>
    public static string? NameProblem(string? name)
    {
        if (name is null) return NameRuleTitle;
        var n = Normalize(name);
        if (n.Length is < MinName or > MaxName) return NameRuleTitle;
        if (!IsLetterOrDigit(n[0])) return NameRuleTitle;
        if (!n.All(c => IsLetterOrDigit(c) || c is '.' or '_' or '-')) return NameRuleTitle;
        if (Guid.TryParseExact(n, "N", out _)) return NameRuleTitle;
        return null;
    }

    /// <summary>
    /// Null when the password is 10 to 128 characters, is not blank and not on the common list (compared in lower case),
    /// and is not the sign-in name (ignoring case). Otherwise the title of the first rule it breaks.
    /// </summary>
    public static string? PasswordProblem(string? password, string name)
    {
        if (password is null || password.Length is < MinPassword or > MaxPassword) return PasswordLengthTitle;
        if (string.IsNullOrWhiteSpace(password) || Common.Value.Contains(password.ToLowerInvariant())) return PasswordCommonTitle;
        if (string.Equals(password, name, StringComparison.OrdinalIgnoreCase)) return PasswordIsNameTitle;
        return null;
    }

    /// <summary>
    /// A name to offer someone from their display name: lower case, spaces as dots, anything outside the name alphabet dropped,
    /// cut to 32 characters, no leading dot, dash or underscore. Empty when nothing is left.
    /// </summary>
    public static string Suggest(string displayName)
    {
        var sb = new StringBuilder();
        foreach (var c in displayName.ToLowerInvariant())
        {
            if (c == ' ') sb.Append('.');
            else if (IsLetterOrDigit(c) || c is '.' or '_' or '-') sb.Append(c);
        }
        var s = sb.Length > MaxName ? sb.ToString(0, MaxName) : sb.ToString();
        return s.TrimStart('.', '_', '-');
    }

    /// <summary>True once the person has chosen a sign-in name; a passkey-only login keeps the placeholder, their id in 32 hex digits.</summary>
    public static bool HasChosenName(MeshsteadUser user) => HasChosenName(user.UserName, user.PersonId);

    /// <summary><see cref="HasChosenName(MeshsteadUser)"/> for a login's name and person alone (a listing that reads no more of the login).</summary>
    public static bool HasChosenName(string? userName, Guid personId) => userName != personId.ToString("N");

    /// <summary>Null when the passkey label trims to 1..64 characters with no control characters.</summary>
    public static string? PasskeyNameProblem(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return PasskeyNameRuleTitle;
        var trimmed = name.Trim();
        if (trimmed.Length is < 1 or > MaxPasskeyName) return PasskeyNameRuleTitle;
        if (trimmed.Any(char.IsControl)) return PasskeyNameRuleTitle;
        return null;
    }

    private static bool IsLetterOrDigit(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static FrozenSet<string> LoadCommon()
    {
        using var stream = typeof(SignInRules).Assembly.GetManifestResourceStream("common-passwords.txt")
            ?? throw new InvalidOperationException("The common-passwords.txt resource is not embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var words = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
            if (line.Length > 0 && line[0] != '#') words.Add(line.ToLowerInvariant());
        return words.ToFrozenSet(StringComparer.Ordinal);
    }
}
