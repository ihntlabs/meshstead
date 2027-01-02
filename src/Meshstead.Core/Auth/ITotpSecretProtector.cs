namespace Meshstead.Auth;

/// <summary>
/// Encrypts and decrypts per-person TOTP secrets at rest without tying sign-in 2FA to sandbox <c>SecretKey</c>.
/// </summary>
public interface ITotpSecretProtector
{
    string Protect(Guid personId, ReadOnlySpan<byte> secretBytes);
    bool TryUnprotect(Guid personId, string protectedSecret, out byte[] secretBytes);
}
