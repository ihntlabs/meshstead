namespace Meshstead.Providers;

/// <summary>Encrypts secrets, such as model provider keys, before they are stored, and decrypts them again.</summary>
public interface ISecretProtector
{
    /// <summary>The encrypted form of <paramref name="plaintext"/>, safe to store.</summary>
    string Protect(string plaintext);

    /// <summary>
    /// Decrypts <paramref name="protectedText"/>. False when it can't be decrypted, for example when the
    /// encryption keys it was made with are gone; it never throws for that.
    /// </summary>
    bool TryUnprotect(string protectedText, out string plaintext);
}
