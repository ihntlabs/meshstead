using System.Security.Cryptography;
using System.Text;
using Meshstead.Artifacts.S3;

namespace Meshstead.Core.Tests.Artifacts;

public sealed class AwsSigV4SignerTests
{
    // Official AWS S3 SigV4 test vector (GET Object):
    // https://docs.aws.amazon.com/AmazonS3/latest/API/sig-v4-header-based-auth.html
    [Fact]
    public void matches_official_aws_s3_get_object_test_vector()
    {
        var uri = new Uri("https://examplebucket.s3.amazonaws.com/test.txt");
        var utc = new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero);
        var headers = new List<(string Name, string Value)>
        {
            ("host", "examplebucket.s3.amazonaws.com"),
            ("range", "bytes=0-9"),
            ("x-amz-content-sha256", AwsSigV4Signer.EmptyPayloadHash),
            ("x-amz-date", "20130524T000000Z"),
        };

        var canonicalRequest = AwsSigV4Signer.BuildCanonicalRequest(
            "GET",
            uri,
            headers,
            AwsSigV4Signer.EmptyPayloadHash,
            out var signedHeaders);

        signedHeaders.ShouldBe("host;range;x-amz-content-sha256;x-amz-date");
        canonicalRequest.ShouldBe(
            "GET\n"
            + "/test.txt\n"
            + "\n"
            + "host:examplebucket.s3.amazonaws.com\n"
            + "range:bytes=0-9\n"
            + "x-amz-content-sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855\n"
            + "x-amz-date:20130524T000000Z\n"
            + "\n"
            + "host;range;x-amz-content-sha256;x-amz-date\n"
            + "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");

        var stringToSign = AwsSigV4Signer.BuildStringToSign(
            "20130524T000000Z",
            "20130524/us-east-1/s3/aws4_request",
            canonicalRequest);

        var signature = AwsSigV4Signer.ComputeSignature(
            "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            "20130524",
            "us-east-1",
            "s3",
            stringToSign);

        signature.ShouldBe("f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41");
    }

    // Official AWS S3 SigV4 test vector (GET Bucket List Objects with query parameters).
    [Fact]
    public void matches_official_aws_s3_list_objects_test_vector()
    {
        var uri = new Uri("https://examplebucket.s3.amazonaws.com/?max-keys=2&prefix=J");
        var headers = new List<(string Name, string Value)>
        {
            ("host", "examplebucket.s3.amazonaws.com"),
            ("x-amz-content-sha256", AwsSigV4Signer.EmptyPayloadHash),
            ("x-amz-date", "20130524T000000Z"),
        };

        var canonicalRequest = AwsSigV4Signer.BuildCanonicalRequest(
            "GET",
            uri,
            headers,
            AwsSigV4Signer.EmptyPayloadHash,
            out var signedHeaders);

        signedHeaders.ShouldBe("host;x-amz-content-sha256;x-amz-date");

        var stringToSign = AwsSigV4Signer.BuildStringToSign(
            "20130524T000000Z",
            "20130524/us-east-1/s3/aws4_request",
            canonicalRequest);

        var signature = AwsSigV4Signer.ComputeSignature(
            "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            "20130524",
            "us-east-1",
            "s3",
            stringToSign);

        signature.ShouldBe("34b48302e7b5fa45bde8084f4b7868a86f0a534bc59db6670ed5711ef69dc6f7");
    }

    [Fact]
    public void sign_populates_host_amz_headers_exact_payload_hash_and_authorization()
    {
        var payload = Encoding.UTF8.GetBytes("hello s3 artifact");
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(payload));
        using var req = new HttpRequestMessage(HttpMethod.Put, "http://127.0.0.1:9000/meshstead/artifacts/abc/123");
        req.Content = new ByteArrayContent(payload);

        var utc = new DateTimeOffset(2026, 12, 12, 5, 30, 0, TimeSpan.Zero);
        AwsSigV4Signer.Sign(req, "AKIAEXAMPLE", "secret-example-key", "us-east-1", payloadHash, utc);

        req.Headers.Host.ShouldBe("127.0.0.1:9000");
        req.Headers.GetValues("x-amz-date").Single().ShouldBe("20261212T053000Z");
        req.Headers.GetValues("x-amz-content-sha256").Single().ShouldBe(payloadHash);
        req.Headers.GetValues("x-amz-content-sha256").Single().ShouldNotBe("UNSIGNED-PAYLOAD");

        var auth = req.Headers.GetValues("Authorization").Single();
        auth.ShouldStartWith("AWS4-HMAC-SHA256 Credential=AKIAEXAMPLE/20261212/us-east-1/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=");
    }

    [Fact]
    public void canonical_query_string_sorts_and_encodes_rfc3986()
    {
        var uri = new Uri("https://s3.example.test/bucket?prefix=artifacts%2Fthread1%2F&list-type=2&continuation-token=tok%2B1%3D%3D");
        var query = AwsSigV4Signer.BuildCanonicalQueryString(uri);

        query.ShouldBe("continuation-token=tok%2B1%3D%3D&list-type=2&prefix=artifacts%2Fthread1%2F");
    }

    [Fact]
    public void uri_encode_preserves_unreserved_and_encodes_reserved_uppercase()
    {
        AwsSigV4Signer.UriEncode("a-z_0.9~A Z/path+1", encodeSlash: true)
            .ShouldBe("a-z_0.9~A%20Z%2Fpath%2B1");
        AwsSigV4Signer.UriEncode("dir/sub file.png", encodeSlash: false)
            .ShouldBe("dir/sub%20file.png");
    }
}
