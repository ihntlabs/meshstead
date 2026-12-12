using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Artifacts.S3;

/// <summary>
/// Dependency-free AWS Signature Version 4 (<c>AWS4-HMAC-SHA256</c>) request signer for S3-compatible APIs.
/// Always signs the exact payload SHA-256 hex digest (never <c>UNSIGNED-PAYLOAD</c>) for broad compatibility
/// across AWS S3, MinIO, Cloudflare R2, Backblaze B2, and Garage.
/// </summary>
public static class AwsSigV4Signer
{
    public const string Algorithm = "AWS4-HMAC-SHA256";
    public const string DefaultService = "s3";

    /// <summary>Lowercase SHA-256 hex digest of an empty payload (<c>""</c>).</summary>
    public const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary>
    /// Signs <paramref name="request"/> in place by setting <c>Host</c>, <c>x-amz-date</c>,
    /// <c>x-amz-content-sha256</c>, and <c>Authorization</c>.
    /// </summary>
    public static void Sign(
        HttpRequestMessage request,
        string accessKeyId,
        string secretAccessKey,
        string region,
        string payloadSha256Hex,
        DateTimeOffset utcNow,
        string service = DefaultService)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestUri is not { IsAbsoluteUri: true } uri)
            throw new ArgumentException("Request URI must be an absolute URI.", nameof(request));

        var utc = utcNow.ToUniversalTime();
        var amzDate = utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var payloadHash = payloadSha256Hex.ToLowerInvariant();
        var hostHeader = FormatHostHeader(uri);

        request.Headers.Host = hostHeader;
        request.Headers.Remove("x-amz-date");
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.Remove("x-amz-content-sha256");
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);

        var headersToSign = CollectSignedHeaders(request, hostHeader, amzDate, payloadHash);
        var canonicalRequest = BuildCanonicalRequest(
            request.Method.Method,
            uri,
            headersToSign,
            payloadHash,
            out var signedHeaders);

        var credentialScope = $"{dateStamp}/{region}/{service}/aws4_request";
        var stringToSign = BuildStringToSign(amzDate, credentialScope, canonicalRequest);
        var signature = ComputeSignature(secretAccessKey, dateStamp, region, service, stringToSign);

        var authHeader = $"{Algorithm} Credential={accessKeyId}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";
        request.Headers.Remove("Authorization");
        request.Headers.TryAddWithoutValidation("Authorization", authHeader);
    }

    /// <summary>Builds the SigV4 canonical request string and outputs the semicolon-delimited signed header list.</summary>
    public static string BuildCanonicalRequest(
        string httpMethod,
        Uri uri,
        IReadOnlyList<(string Name, string Value)> headers,
        string payloadSha256Hex,
        out string signedHeaders)
    {
        var canonicalUri = BuildCanonicalUri(uri);
        var canonicalQuery = BuildCanonicalQueryString(uri);

        var sorted = headers
            .Select(h => (Name: h.Name.Trim().ToLowerInvariant(), Value: NormalizeHeaderValue(h.Value)))
            .GroupBy(h => h.Name, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (Name: g.Key, Value: string.Join(',', g.Select(x => x.Value))))
            .ToList();

        var canonicalHeaders = new StringBuilder();
        foreach (var (name, value) in sorted)
        {
            canonicalHeaders.Append(name).Append(':').Append(value).Append('\n');
        }

        signedHeaders = string.Join(';', sorted.Select(h => h.Name));

        return $"{httpMethod.ToUpperInvariant()}\n{canonicalUri}\n{canonicalQuery}\n{canonicalHeaders}\n{signedHeaders}\n{payloadSha256Hex.ToLowerInvariant()}";
    }

    /// <summary>Builds the SigV4 string-to-sign from timestamp, credential scope, and canonical request.</summary>
    public static string BuildStringToSign(string amzDate, string credentialScope, string canonicalRequest)
    {
        var canonicalHash = Sha256Hex(canonicalRequest);
        return $"{Algorithm}\n{amzDate}\n{credentialScope}\n{canonicalHash}";
    }

    /// <summary>Derives the AWS4 signing key and computes the lowercase hex HMAC-SHA256 signature.</summary>
    public static string ComputeSignature(
        string secretAccessKey,
        string dateStamp,
        string region,
        string service,
        string stringToSign)
    {
        var kSecret = Encoding.UTF8.GetBytes("AWS4" + secretAccessKey);
        var kDate = HmacSha256(kSecret, dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        var kSigning = HmacSha256(kService, "aws4_request");
        var sigBytes = HmacSha256(kSigning, stringToSign);
        return Convert.ToHexStringLower(sigBytes);
    }

    /// <summary>Encodes the URI path per RFC 3986, preserving <c>'/'</c> separators.</summary>
    public static string BuildCanonicalUri(Uri uri)
    {
        var rawPath = uri.AbsolutePath;
        if (string.IsNullOrEmpty(rawPath) || rawPath == "/")
            return "/";

        var segments = rawPath.Split('/');
        var sb = new StringBuilder(rawPath.Length + 16);
        for (var i = 0; i < segments.Length; i++)
        {
            if (i > 0) sb.Append('/');
            var decoded = Uri.UnescapeDataString(segments[i]);
            sb.Append(UriEncode(decoded, encodeSlash: true));
        }

        return sb.Length == 0 ? "/" : sb.ToString();
    }

    /// <summary>Parses, RFC 3986-encodes, and lexicographically sorts query parameters.</summary>
    public static string BuildCanonicalQueryString(Uri uri)
    {
        var query = uri.Query;
        if (string.IsNullOrEmpty(query) || query == "?")
            return "";

        var trimmed = query[0] == '?' ? query[1..] : query;
        var pairs = new List<(string Key, string Value)>();

        foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var rawKey = eq >= 0 ? part[..eq] : part;
            var rawVal = eq >= 0 ? part[(eq + 1)..] : "";

            var encodedKey = UriEncode(Uri.UnescapeDataString(rawKey), encodeSlash: true);
            var encodedVal = UriEncode(Uri.UnescapeDataString(rawVal), encodeSlash: true);
            pairs.Add((encodedKey, encodedVal));
        }

        pairs.Sort((a, b) =>
        {
            var cmp = StringComparer.Ordinal.Compare(a.Key, b.Key);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Value, b.Value);
        });

        var sb = new StringBuilder();
        for (var i = 0; i < pairs.Count; i++)
        {
            if (i > 0) sb.Append('&');
            sb.Append(pairs[i].Key).Append('=').Append(pairs[i].Value);
        }

        return sb.ToString();
    }

    /// <summary>
    /// RFC 3986 percent-encoding with uppercase hex digits. Unreserved characters
    /// (<c>A-Z</c>, <c>a-z</c>, <c>0-9</c>, <c>-</c>, <c>_</c>, <c>.</c>, <c>~</c>) are left unencoded.
    /// </summary>
    public static string UriEncode(string input, bool encodeSlash)
    {
        if (string.IsNullOrEmpty(input))
            return "";

        var bytes = Encoding.UTF8.GetBytes(input);
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (IsUnreserved(b) || (!encodeSlash && b == (byte)'/'))
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%');
                sb.Append(HexUpper[b >> 4]);
                sb.Append(HexUpper[b & 0x0F]);
            }
        }

        return sb.ToString();
    }

    public static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static string Sha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    public static string FormatHostHeader(Uri uri) =>
        uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";

    private static List<(string Name, string Value)> CollectSignedHeaders(
        HttpRequestMessage request,
        string hostHeader,
        string amzDate,
        string payloadHash)
    {
        var list = new List<(string Name, string Value)>
        {
            ("host", hostHeader),
            ("x-amz-content-sha256", payloadHash),
            ("x-amz-date", amzDate),
        };

        foreach (var header in request.Headers)
        {
            if (header.Key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase)
                && !header.Key.Equals("x-amz-date", StringComparison.OrdinalIgnoreCase)
                && !header.Key.Equals("x-amz-content-sha256", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var val in header.Value)
                    list.Add((header.Key, val));
            }
        }

        return list;
    }

    private static string NormalizeHeaderValue(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        var trimmed = value.Trim();
        var sb = new StringBuilder(trimmed.Length);
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (ch == ' ' || ch == '\t')
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        return sb.ToString();
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private static bool IsUnreserved(byte b) =>
        (b >= (byte)'A' && b <= (byte)'Z')
        || (b >= (byte)'a' && b <= (byte)'z')
        || (b >= (byte)'0' && b <= (byte)'9')
        || b == (byte)'-'
        || b == (byte)'_'
        || b == (byte)'.'
        || b == (byte)'~';

    private const string HexUpper = "0123456789ABCDEF";
}
