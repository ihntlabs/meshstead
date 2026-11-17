using Microsoft.AspNetCore.DataProtection;
using Meshstead.Providers;
using Meshstead.Secrets;

namespace Meshstead.Web.Admin;

/// <summary>
/// Encrypts provider keys with ASP.NET Data Protection, whose keys belong to this install and live in its
/// data volume. A key encrypted by another install, or after the data volume's keys were lost, can't be read.
/// </summary>
public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    public const string Purpose = "Meshstead.ProviderKeys.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public string Protect(string plaintext) => _protector.Protect(plaintext);

    public bool TryUnprotect(string protectedText, out string plaintext)
    {
        try
        {
            plaintext = _protector.Unprotect(protectedText);
            return true;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException)
        {
            plaintext = "";
            return false;
        }
    }
}
