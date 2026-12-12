using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Meshstead.Artifacts;
using Meshstead.Artifacts.S3;

namespace Meshstead.Core.Tests.Artifacts;

/// <summary>
/// Full <see cref="IArtifactFileStore"/> contract suite against an in-process HTTP/1.1 mock S3 server
/// that verifies real AWS SigV4 signatures and exact payload SHA-256 hashes on every PUT, GET, DELETE,
/// and paginated ListObjectsV2 request.
/// </summary>
public sealed class S3ArtifactFileStoreTests : IAsyncDisposable
{
    private const string Bucket = "meshstead-artifacts";
    private const string Region = "us-east-1";
    private const string AccessKey = "AKIAMESHSTEADTEST";
    private const string SecretKey = "super-secret-s3-key-for-testing-1234567890";

    private readonly MockS3HttpServer _server;
    private readonly S3ArtifactFileStore _store;

    public S3ArtifactFileStoreTests()
    {
        _server = new MockS3HttpServer(AccessKey, SecretKey, Region, maxKeysPerPage: 2);
        var settings = new ArtifactSettings
        {
            S3 = new S3ArtifactSettings
            {
                Endpoint = _server.BaseUrl,
                Bucket = Bucket,
                Region = Region,
                AccessKeyId = AccessKey,
                SecretAccessKey = SecretKey,
                KeyPrefix = "artifacts",
                ForcePathStyle = true,
            },
        };
        _store = new S3ArtifactFileStore(settings, () => new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }));
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private static byte[] RandomBytes(int length) => RandomNumberGenerator.GetBytes(length);

    [Fact]
    public async Task bytes_come_back_exactly_with_size_hash_and_seekable_stream_above_2mib_spool_threshold()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();
        // > 2 MiB exercises temp-file spool promotion on both WriteAsync and OpenReadAsync.
        var bytes = RandomBytes(3 * 1024 * 1024 + 137);

        var stored = await _store.WriteAsync(thread, id, new MemoryStream(bytes), 26_214_400, CancellationToken.None);

        stored.ShouldNotBeNull();
        stored.Size.ShouldBe(bytes.Length);
        stored.Sha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        _server.PutCount.ShouldBe(1);
        _server.VerifiedSignatureCount.ShouldBe(1);

        await using var read = await _store.OpenReadAsync(thread, id, CancellationToken.None);
        read.ShouldNotBeNull();
        read.CanSeek.ShouldBeTrue();
        read.Length.ShouldBe(bytes.Length);

        // Verify rewindability (as required by ChatAttachmentPolicy.ValidateAsync and VoiceService).
        var head = new byte[64];
        (await read.ReadAsync(head)).ShouldBe(64);
        head.ShouldBe(bytes[..64]);
        read.Position = 0;

        using var copy = new MemoryStream();
        await read.CopyToAsync(copy);
        copy.ToArray().ShouldBe(bytes);
    }

    [Fact]
    public async Task open_read_seekable_stream_works_directly_with_chat_attachment_policy_validation()
    {
        var thread = Guid.NewGuid();
        var jsonId = ArtifactIds.New();
        var jsonBytes = Encoding.UTF8.GetBytes("""{"ok":true,"items":[1,2,3]}""");
        var storedJson = await _store.WriteAsync(thread, jsonId, new MemoryStream(jsonBytes), 1024, CancellationToken.None);
        storedJson.ShouldNotBeNull();

        await using (var stream = await _store.OpenReadAsync(thread, jsonId, CancellationToken.None))
        {
            stream.ShouldNotBeNull();
            stream.CanSeek.ShouldBeTrue();
            var (validated, error) = await ChatAttachmentPolicy.ValidateAsync(stream, "application/json", "data.json", storedJson.Size, CancellationToken.None);
            error.ShouldBeNull();
            validated.ShouldNotBeNull();
            validated.MediaType.ShouldBe("application/json");
        }

        var pngId = ArtifactIds.New();
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        var storedPng = await _store.WriteAsync(thread, pngId, new MemoryStream(pngBytes), 1024, CancellationToken.None);
        storedPng.ShouldNotBeNull();

        await using (var stream = await _store.OpenReadAsync(thread, pngId, CancellationToken.None))
        {
            stream.ShouldNotBeNull();
            var (validated, error) = await ChatAttachmentPolicy.ValidateAsync(stream, "image/png", "photo.png", storedPng.Size, CancellationToken.None);
            error.ShouldBeNull();
            validated.ShouldNotBeNull();
            validated.MediaType.ShouldBe("image/png");
        }
    }

    [Fact]
    public async Task a_write_of_exactly_the_cap_is_kept()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();
        var bytes = RandomBytes(4096);

        var stored = await _store.WriteAsync(thread, id, new MemoryStream(bytes), 4096, CancellationToken.None);

        stored.ShouldNotBeNull();
        stored.Size.ShouldBe(4096);
        _server.PutCount.ShouldBe(1);
    }

    [Fact]
    public async Task a_write_one_byte_over_the_cap_returns_null_without_sending_put()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();

        var stored = await _store.WriteAsync(thread, id, new MemoryStream(RandomBytes(4097)), 4096, CancellationToken.None);

        stored.ShouldBeNull();
        _server.PutCount.ShouldBe(0);
        (await _store.OpenReadAsync(thread, id, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task a_cancelled_or_failing_source_sends_no_put()
    {
        var thread = Guid.NewGuid();
        var id = ArtifactIds.New();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(
            _store.WriteAsync(thread, id, new MemoryStream(RandomBytes(100)), 1024, cts.Token));
        _server.PutCount.ShouldBe(0);

        await Should.ThrowAsync<IOException>(
            _store.WriteAsync(thread, id, new FailingStream(), 1024, CancellationToken.None));
        _server.PutCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("0123456789abcdef0123456789abcde")]
    public async Task bad_artifact_id_is_refused_before_any_http_call(string id)
    {
        var thread = Guid.NewGuid();

        await Should.ThrowAsync<ArgumentException>(() => _store.WriteAsync(thread, id, new MemoryStream([1]), 10, CancellationToken.None));
        await Should.ThrowAsync<ArgumentException>(() => _store.OpenReadAsync(thread, id, CancellationToken.None));
        await Should.ThrowAsync<ArgumentException>(() => _store.DeleteAsync(thread, id));

        _server.TotalRequests.ShouldBe(0);
    }

    [Fact]
    public async Task deleting_a_file_removes_it_and_deleting_missing_is_quiet()
    {
        var thread = Guid.NewGuid();
        var kept = ArtifactIds.New();
        var gone = ArtifactIds.New();
        await _store.WriteAsync(thread, kept, new MemoryStream([1, 2, 3]), 100, CancellationToken.None);
        await _store.WriteAsync(thread, gone, new MemoryStream([4, 5, 6]), 100, CancellationToken.None);

        await _store.DeleteAsync(thread, gone);
        await _store.DeleteAsync(thread, gone);
        await _store.DeleteAsync(Guid.NewGuid(), ArtifactIds.New());

        (await _store.OpenReadAsync(thread, gone, CancellationToken.None)).ShouldBeNull();
        await using var control = await _store.OpenReadAsync(thread, kept, CancellationToken.None);
        control.ShouldNotBeNull();
    }

    [Fact]
    public async Task delete_thread_paginates_list_objects_v2_and_deletes_only_target_thread()
    {
        var doomed = Guid.NewGuid();
        var other = Guid.NewGuid();
        var doomedIds = Enumerable.Range(0, 5).Select(_ => ArtifactIds.New()).ToList();
        var otherId = ArtifactIds.New();

        foreach (var id in doomedIds)
            await _store.WriteAsync(doomed, id, new MemoryStream([1, 2, 3]), 100, CancellationToken.None);
        await _store.WriteAsync(other, otherId, new MemoryStream([9, 8, 7]), 100, CancellationToken.None);

        await _store.DeleteThreadAsync(doomed);
        await _store.DeleteThreadAsync(Guid.NewGuid()); // quiet when empty

        // 5 keys with page size 2 requires 3 ListObjectsV2 requests for doomed + 1 for empty thread = 4.
        _server.ListCount.ShouldBeGreaterThanOrEqualTo(3);

        foreach (var id in doomedIds)
            (await _store.OpenReadAsync(doomed, id, CancellationToken.None)).ShouldBeNull();

        await using var control = await _store.OpenReadAsync(other, otherId, CancellationToken.None);
        control.ShouldNotBeNull();
    }

    [Fact]
    public async Task wrong_secret_key_is_rejected_by_sigv4_verifier()
    {
        var badStore = new S3ArtifactFileStore(
            new S3ArtifactSettings
            {
                Endpoint = _server.BaseUrl,
                Bucket = Bucket,
                Region = Region,
                AccessKeyId = AccessKey,
                SecretAccessKey = "wrong-secret-key-9999999999999",
                ForcePathStyle = true,
            },
            () => new HttpClient());

        var ex = await Should.ThrowAsync<HttpRequestException>(
            badStore.WriteAsync(Guid.NewGuid(), ArtifactIds.New(), new MemoryStream([1, 2, 3]), 100, CancellationToken.None));
        ex.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public void virtual_host_style_builds_expected_uris()
    {
        var s3 = new S3ArtifactSettings
        {
            Endpoint = "https://s3.us-east-1.amazonaws.com",
            Bucket = "my-bucket",
            Region = "us-east-1",
            AccessKeyId = "AKIA1234",
            SecretAccessKey = "secret1234567890",
            KeyPrefix = "mesh",
            ForcePathStyle = false,
        };
        var store = new S3ArtifactFileStore(s3, () => new HttpClient());
        var tid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var id = "0123456789abcdef0123456789abcdef";

        store.BuildObjectUri(store.ObjectKey(tid, id)).ToString()
            .ShouldBe("https://my-bucket.s3.us-east-1.amazonaws.com/mesh/11111111222233334444555555555555/0123456789abcdef0123456789abcdef");

        store.BuildListObjectsV2Uri(store.ThreadPrefix(tid), "tok+1").ToString()
            .ShouldBe("https://my-bucket.s3.us-east-1.amazonaws.com/?list-type=2&prefix=mesh%2F11111111222233334444555555555555%2F&continuation-token=tok%2B1");
    }

    [Fact]
    public async Task settings_validation_and_known_secrets_behave_cleanly()
    {
        var defaults = new ArtifactSettings();
        defaults.IsS3Configured.ShouldBeFalse();
        Should.NotThrow(defaults.Validate);
        (await new S3ArtifactKnownSecrets(defaults).ListAsync(CancellationToken.None)).ShouldBeEmpty();

        var partial = new ArtifactSettings { S3 = new S3ArtifactSettings { Endpoint = "http://localhost:9000" } };
        Should.Throw<InvalidOperationException>(partial.Validate).Message.ShouldContain("Bucket");

        var badEndpoint = new ArtifactSettings
        {
            S3 = new S3ArtifactSettings
            {
                Endpoint = "ftp://bad.example",
                Bucket = "b",
                AccessKeyId = "k",
                SecretAccessKey = "s",
            },
        };
        Should.Throw<InvalidOperationException>(badEndpoint.Validate).Message.ShouldContain("Endpoint");

        var configured = new ArtifactSettings
        {
            S3 = new S3ArtifactSettings
            {
                Endpoint = "https://r2.example.com",
                Bucket = "meshstead",
                Region = "auto",
                AccessKeyId = "ak",
                SecretAccessKey = "my-secret-access-key-xyz",
            },
        };
        configured.IsS3Configured.ShouldBeTrue();
        Should.NotThrow(configured.Validate);
        (await new S3ArtifactKnownSecrets(configured).ListAsync(CancellationToken.None)).ShouldBe(["my-secret-access-key-xyz"]);
    }

    private sealed class FailingStream : Stream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("source stream failed");
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Minimal in-process HTTP/1.1 mock S3 server over loopback <see cref="TcpListener"/> that parses real wire
    /// requests and verifies AWS SigV4 Authorization signatures and exact x-amz-content-sha256 digests.
    /// </summary>
    private sealed class MockS3HttpServer : IAsyncDisposable
    {
        private readonly string _accessKey;
        private readonly string _secretKey;
        private readonly string _region;
        private readonly int _maxKeysPerPage;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly ConcurrentDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);

        private int _totalRequests;
        private int _putCount;
        private int _listCount;
        private int _verifiedSignatureCount;

        public string BaseUrl { get; }
        public int TotalRequests => Volatile.Read(ref _totalRequests);
        public int PutCount => Volatile.Read(ref _putCount);
        public int ListCount => Volatile.Read(ref _listCount);
        public int VerifiedSignatureCount => Volatile.Read(ref _verifiedSignatureCount);

        public MockS3HttpServer(string accessKey, string secretKey, string region, int maxKeysPerPage = 2)
        {
            _accessKey = accessKey;
            _secretKey = secretKey;
            _region = region;
            _maxKeysPerPage = maxKeysPerPage;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleConnectionAsync(tcp), _cts.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        private async Task HandleConnectionAsync(TcpClient tcp)
        {
            using (tcp)
            await using (var stream = tcp.GetStream())
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var request = await ReadHttpRequestAsync(stream, _cts.Token);
                        if (request is null)
                            break;

                        Interlocked.Increment(ref _totalRequests);
                        var (statusCode, statusText, contentType, responseBody) = Dispatch(request);
                        await WriteHttpResponseAsync(stream, statusCode, statusText, contentType, responseBody, _cts.Token);

                        if (request.Headers.TryGetValue("connection", out var conn)
                            && conn.Equals("close", StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            }
        }

        private (int Status, string Reason, string ContentType, byte[] Body) Dispatch(ParsedRequest req)
        {
            if (!VerifySigV4(req))
                return (403, "Forbidden", "application/xml", Encoding.UTF8.GetBytes("<Error><Code>SignatureDoesNotMatch</Code></Error>"));

            Interlocked.Increment(ref _verifiedSignatureCount);

            var fullUri = new Uri($"{BaseUrl}{req.Target}", UriKind.Absolute);
            var segments = fullUri.AbsolutePath.TrimStart('/').Split('/', 2);
            var key = segments.Length == 2 ? Uri.UnescapeDataString(segments[1]) : "";

            if (req.Method == "PUT")
            {
                Interlocked.Increment(ref _putCount);
                _objects[key] = req.Body;
                return (200, "OK", "application/octet-stream", []);
            }

            if (req.Method == "GET" && fullUri.Query.Contains("list-type=2", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _listCount);
                var queryParams = ParseQuery(fullUri.Query);
                queryParams.TryGetValue("prefix", out var prefix);
                queryParams.TryGetValue("continuation-token", out var token);

                var matching = _objects.Keys
                    .Where(k => string.IsNullOrEmpty(prefix) || k.StartsWith(prefix, StringComparison.Ordinal))
                    .Where(k => string.IsNullOrEmpty(token) || StringComparer.Ordinal.Compare(k, token) > 0)
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList();

                var page = matching.Take(_maxKeysPerPage).ToList();
                var isTruncated = matching.Count > page.Count;
                var nextToken = isTruncated ? page[^1] : null;

                XNamespace ns = "http://s3.amazonaws.com/doc/2006-03-01/";
                var root = new XElement(ns + "ListBucketResult",
                    new XElement(ns + "IsTruncated", isTruncated ? "true" : "false"),
                    nextToken is not null ? new XElement(ns + "NextContinuationToken", nextToken) : null,
                    page.Select(k => new XElement(ns + "Contents", new XElement(ns + "Key", k))));

                return (200, "OK", "application/xml", Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting)));
            }

            if (req.Method == "GET")
            {
                if (_objects.TryGetValue(key, out var bytes))
                    return (200, "OK", "application/octet-stream", bytes);
                return (404, "Not Found", "application/xml", Encoding.UTF8.GetBytes("<Error><Code>NoSuchKey</Code></Error>"));
            }

            if (req.Method == "DELETE")
            {
                _objects.TryRemove(key, out _);
                return (204, "No Content", "application/octet-stream", []);
            }

            return (405, "Method Not Allowed", "text/plain", []);
        }

        private bool VerifySigV4(ParsedRequest req)
        {
            if (!req.Headers.TryGetValue("authorization", out var auth)
                || !req.Headers.TryGetValue("x-amz-date", out var amzDate)
                || !req.Headers.TryGetValue("x-amz-content-sha256", out var payloadHash))
            {
                return false;
            }

            // Verify actual body matches x-amz-content-sha256 (exact digest, never UNSIGNED-PAYLOAD).
            var actualHash = AwsSigV4Signer.Sha256Hex(req.Body);
            if (!string.Equals(actualHash, payloadHash, StringComparison.Ordinal))
                return false;

            if (!auth.StartsWith("AWS4-HMAC-SHA256 ", StringComparison.Ordinal))
                return false;

            var parts = auth["AWS4-HMAC-SHA256 ".Length..]
                .Split(',', StringSplitOptions.TrimEntries)
                .Select(p => p.Split('=', 2))
                .Where(kv => kv.Length == 2)
                .ToDictionary(kv => kv[0], kv => kv[1], StringComparer.Ordinal);

            if (!parts.TryGetValue("Credential", out var credential)
                || !parts.TryGetValue("SignedHeaders", out var signedHeadersStr)
                || !parts.TryGetValue("Signature", out var providedSig))
            {
                return false;
            }

            var credParts = credential.Split('/');
            if (credParts.Length != 5
                || credParts[0] != _accessKey
                || credParts[2] != _region
                || credParts[3] != "s3"
                || credParts[4] != "aws4_request")
            {
                return false;
            }

            var dateStamp = credParts[1];
            var signedHeaderNames = signedHeadersStr.Split(';', StringSplitOptions.RemoveEmptyEntries);
            var headersForCanonical = new List<(string Name, string Value)>();
            foreach (var name in signedHeaderNames)
            {
                if (!req.Headers.TryGetValue(name, out var val))
                    return false;
                headersForCanonical.Add((name, val));
            }

            var fullUri = new Uri($"{BaseUrl}{req.Target}", UriKind.Absolute);
            var canonical = AwsSigV4Signer.BuildCanonicalRequest(
                req.Method,
                fullUri,
                headersForCanonical,
                payloadHash,
                out var computedSignedHeaders);

            if (computedSignedHeaders != signedHeadersStr)
                return false;

            var scope = $"{dateStamp}/{_region}/s3/aws4_request";
            var stringToSign = AwsSigV4Signer.BuildStringToSign(amzDate, scope, canonical);
            var expectedSig = AwsSigV4Signer.ComputeSignature(_secretKey, dateStamp, _region, "s3", stringToSign);

            return string.Equals(expectedSig, providedSig, StringComparison.Ordinal);
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            var trimmed = query.TrimStart('?');
            foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                var k = Uri.UnescapeDataString(eq >= 0 ? part[..eq] : part);
                var v = Uri.UnescapeDataString(eq >= 0 ? part[(eq + 1)..] : "");
                dict[k] = v;
            }
            return dict;
        }

        private static async Task<ParsedRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var headerBytes = new MemoryStream();
            var single = new byte[1];
            var matched = 0;
            while (true)
            {
                var n = await stream.ReadAsync(single, ct);
                if (n == 0)
                    return null;
                headerBytes.WriteByte(single[0]);
                matched = single[0] switch
                {
                    (byte)'\r' when matched is 0 or 2 => matched + 1,
                    (byte)'\n' when matched is 1 or 3 => matched + 1,
                    _ => 0,
                };
                if (matched == 4)
                    break;
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
                return null;

            var reqLine = lines[0].Split(' ', 3);
            if (reqLine.Length < 2)
                return null;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                var name = lines[i][..colon].Trim();
                var value = lines[i][(colon + 1)..].Trim();
                headers[name] = value;
            }

            byte[] body = [];
            if (headers.TryGetValue("content-length", out var lenStr) && int.TryParse(lenStr, out var contentLength) && contentLength > 0)
            {
                body = new byte[contentLength];
                var readTotal = 0;
                while (readTotal < contentLength)
                {
                    var n = await stream.ReadAsync(body.AsMemory(readTotal, contentLength - readTotal), ct);
                    if (n == 0) break;
                    readTotal += n;
                }
            }

            return new ParsedRequest(reqLine[0], reqLine[1], headers, body);
        }

        private static async Task WriteHttpResponseAsync(
            NetworkStream stream,
            int statusCode,
            string reason,
            string contentType,
            byte[] body,
            CancellationToken ct)
        {
            var header = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
            if (body.Length > 0)
                await stream.WriteAsync(body, ct);
            await stream.FlushAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try { await _acceptLoop; } catch { }
            _cts.Dispose();
        }

        private sealed record ParsedRequest(string Method, string Target, Dictionary<string, string> Headers, byte[] Body);
    }
}
