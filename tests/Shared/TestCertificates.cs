using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Meshstead.TestSupport;

/// <summary>
/// A test CA and one server certificate for a name, shared by the loopback HTTPS fixtures (the package index in
/// <c>WorkspaceEndToEndTests</c> and the Git smart-HTTP fixture in <c>TestGitServer</c>). The certificates carry the extensions a
/// strict TLS stack asks for: a critical CA basic constraint and key usage on the CA, and on the server a subject alternative name,
/// an authority key identifier and the server-auth usage.
/// </summary>
internal static class TestCertificates
{
    /// <summary>The CA's certificate, PEM: what a workspace command writes to trust the fixture over TLS.</summary>
    public sealed record Issued(X509Certificate2 Server, X509Certificate2 Ca, string CaPem);

    /// <summary>One server certificate for every one of <paramref name="hostNames"/>, the first its subject.</summary>
    public static Issued For(params string[] hostNames)
    {
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        var until = DateTimeOffset.UtcNow.AddDays(2);
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caRequest = new CertificateRequest("CN=Meshstead test CA", caKey, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        caRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caRequest.PublicKey, false));
        using var ca = caRequest.CreateSelfSigned(from, until);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + hostNames[0], key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        foreach (var name in hostNames) names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7f;
        using var issued = request.Create(ca, from, until, serial);
        using var withKey = issued.CopyWithPrivateKey(key);
        // Through PKCS#12, so the key is one Kestrel's TLS can use on every platform. The CA is handed back cert-only: a
        // trust anchor, never a signing key.
        var server = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
        return new(server, X509CertificateLoader.LoadCertificate(ca.Export(X509ContentType.Cert)), ca.ExportCertificatePem());
    }
}
