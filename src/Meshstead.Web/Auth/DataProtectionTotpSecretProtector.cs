using System.Buffers.Text;
using System.Security.Cryptography;
using Meshstead.Auth;
using Microsoft.AspNetCore.DataProtection;

namespace Meshstead.Web.Auth;

/// <summary>
/// Encrypts per-person TOTP seeds with ASP.NET Core Data Protection using a person-scoped sub-protector
/// so login 2FA works zero-config from <c>{DataDir}/keys</c> and never depends on sandbox <c>SecretKey</c>.
/// </summary>
public sealed class DataProtectionTotpSecretProtector(IDataProtectionProvider provider) : ITotpSecretProtector
{
    public const string Purpose = "Meshstead.Auth.TotpSecret.v1";

    public string Protect(Guid personId, ReadOnlySpan<byte> secretBytes)
    {
        var protector = CreateProtector(personId);
        var buffer = secretBytes.ToArray();
        try
        {
            var protectedBytes = protector.Protect(buffer);
            return Base64Url.EncodeToString(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    public bool TryUnprotect(Guid personId, string protectedSecret, out byte[] secretBytes)
    {
        secretBytes = [];
        if (string.IsNullOrWhiteSpace(protectedSecret))
            return false;

        byte[] protectedBytes;
        try
        {
            protectedBytes = Base64Url.DecodeFromChars(protectedSecret);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            var protector = CreateProtector(personId);
            secretBytes = protector.Unprotect(protectedBytes);
            return true;
        }
        catch (CryptographicException)
        {
            secretBytes = [];
            return false;
        }
        catch (FormatException)
        {
            secretBytes = [];
            return false;
        }
    }

    private IDataProtector CreateProtector(Guid personId) =>
        provider.CreateProtector(Purpose, personId.ToString("D"));
}
