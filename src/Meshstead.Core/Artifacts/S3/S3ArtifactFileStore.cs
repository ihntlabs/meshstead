using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace Meshstead.Artifacts.S3;

/// <summary>
/// S3-compatible <see cref="IArtifactFileStore"/> using dependency-free AWS SigV4 over <see cref="HttpClient"/>.
/// Stores objects under <c>{KeyPrefix}/{threadId:N}/{artifactId}</c>. Preserves every <see cref="IArtifactFileStore"/>
/// contract invariant: validates <see cref="ArtifactIds.IsValid"/> before building keys, rejects oversized streams without
/// sending a <c>PUT</c>, returns seekable streams (<see cref="Stream.CanSeek"/> == <c>true</c>) from
/// <see cref="OpenReadAsync"/>, and paginates <c>ListObjectsV2</c> on <see cref="DeleteThreadAsync"/>.
/// </summary>
public sealed class S3ArtifactFileStore : IArtifactFileStore
{
    private const int BufferSize = 81_920;
    private const int InMemoryThresholdBytes = 2 * 1024 * 1024;
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly S3ArtifactSettings _s3;
    private readonly Uri _endpointUri;
    private readonly string _bucket;
    private readonly string _region;
    private readonly string _accessKeyId;
    private readonly string _secretAccessKey;
    private readonly string _keyPrefix;
    private readonly Func<HttpClient> _clientFactory;
    private readonly TimeProvider _clock;

    public S3ArtifactFileStore(
        ArtifactSettings settings,
        Func<HttpClient> clientFactory,
        TimeProvider? clock = null)
        : this(settings.S3, clientFactory, clock)
    {
    }

    public S3ArtifactFileStore(
        S3ArtifactSettings s3,
        Func<HttpClient> clientFactory,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(s3);
        ArgumentNullException.ThrowIfNull(clientFactory);

        if (!s3.HasAnySetting)
            throw new InvalidOperationException($"{S3ArtifactSettings.Section} is not configured.");
        s3.Validate();

        _s3 = s3;
        _endpointUri = new Uri(s3.Endpoint!.Trim().TrimEnd('/'), UriKind.Absolute);
        _bucket = s3.Bucket!.Trim();
        _region = s3.Region.Trim();
        _accessKeyId = s3.AccessKeyId!;
        _secretAccessKey = s3.SecretAccessKey!;
        _keyPrefix = s3.NormalizedKeyPrefix;
        _clientFactory = clientFactory;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<StoredFile?> WriteAsync(Guid threadId, string artifactId, Stream source, long maxBytes, CancellationToken ct)
    {
        RequireValid(artifactId);

        var (spool, size, sha256) = await SpoolAndHashAsync(source, maxBytes, ct);
        if (spool is null || sha256 is null)
            return null;

        await using (spool)
        {
            spool.Position = 0;
            var objectUri = BuildObjectUri(ObjectKey(threadId, artifactId));

            using var client = _clientFactory();
            using var request = new HttpRequestMessage(HttpMethod.Put, objectUri);
            var content = new StreamContent(spool);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentLength = size;
            request.Content = content;

            AwsSigV4Signer.Sign(request, _accessKeyId, _secretAccessKey, _region, sha256, _clock.GetUtcNow());

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"S3 PUT failed with HTTP {(int)response.StatusCode}.",
                    inner: null,
                    response.StatusCode);
            }

            return new StoredFile(size, sha256);
        }
    }

    public async Task<Stream?> OpenReadAsync(Guid threadId, string artifactId, CancellationToken ct)
    {
        RequireValid(artifactId);
        ct.ThrowIfCancellationRequested();

        var objectUri = BuildObjectUri(ObjectKey(threadId, artifactId));
        using var client = _clientFactory();
        using var request = new HttpRequestMessage(HttpMethod.Get, objectUri);
        AwsSigV4Signer.Sign(request, _accessKeyId, _secretAccessKey, _region, AwsSigV4Signer.EmptyPayloadHash, _clock.GetUtcNow());

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"S3 GET failed with HTTP {(int)response.StatusCode}.",
                inner: null,
                response.StatusCode);
        }

        await using var bodyStream = await response.Content.ReadAsStreamAsync(ct);
        return await SpoolSeekableReadStreamAsync(bodyStream, response.Content.Headers.ContentLength, ct);
    }

    public async Task DeleteAsync(Guid threadId, string artifactId)
    {
        RequireValid(artifactId);
        await DeleteObjectKeyAsync(ObjectKey(threadId, artifactId), CancellationToken.None);
    }

    public async Task DeleteThreadAsync(Guid threadId)
    {
        var prefix = ThreadPrefix(threadId);
        string? continuationToken = null;

        using var client = _clientFactory();
        while (true)
        {
            var listUri = BuildListObjectsV2Uri(prefix, continuationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, listUri);
            AwsSigV4Signer.Sign(request, _accessKeyId, _secretAccessKey, _region, AwsSigV4Signer.EmptyPayloadHash, _clock.GetUtcNow());

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, CancellationToken.None);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return;

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"S3 ListObjectsV2 failed with HTTP {(int)response.StatusCode}.",
                    inner: null,
                    response.StatusCode);
            }

            var xml = await response.Content.ReadAsStringAsync(CancellationToken.None);
            var (keys, isTruncated, nextToken) = ParseListObjectsV2(xml);

            foreach (var key in keys)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                await DeleteObjectKeyAsync(client, key, CancellationToken.None);
            }

            if (!isTruncated || string.IsNullOrEmpty(nextToken))
                break;

            continuationToken = nextToken;
        }
    }

    internal string ObjectKey(Guid threadId, string artifactId) =>
        string.IsNullOrEmpty(_keyPrefix)
            ? $"{threadId:N}/{artifactId}"
            : $"{_keyPrefix}/{threadId:N}/{artifactId}";

    internal string ThreadPrefix(Guid threadId) =>
        string.IsNullOrEmpty(_keyPrefix)
            ? $"{threadId:N}/"
            : $"{_keyPrefix}/{threadId:N}/";

    internal Uri BuildObjectUri(string objectKey)
    {
        var encodedKey = AwsSigV4Signer.UriEncode(objectKey, encodeSlash: false);
        var basePath = _endpointUri.AbsolutePath.TrimEnd('/');

        if (_s3.ForcePathStyle)
        {
            var encodedBucket = AwsSigV4Signer.UriEncode(_bucket, encodeSlash: true);
            var builder = new UriBuilder(_endpointUri)
            {
                Path = $"{basePath}/{encodedBucket}/{encodedKey}",
                Query = "",
                Fragment = "",
            };
            return builder.Uri;
        }
        else
        {
            var builder = new UriBuilder(_endpointUri)
            {
                Host = $"{_bucket}.{_endpointUri.Host}",
                Path = $"{basePath}/{encodedKey}",
                Query = "",
                Fragment = "",
            };
            return builder.Uri;
        }
    }

    internal Uri BuildListObjectsV2Uri(string prefix, string? continuationToken)
    {
        var basePath = _endpointUri.AbsolutePath.TrimEnd('/');
        var query = $"list-type=2&prefix={AwsSigV4Signer.UriEncode(prefix, encodeSlash: true)}";
        if (!string.IsNullOrEmpty(continuationToken))
            query += $"&continuation-token={AwsSigV4Signer.UriEncode(continuationToken, encodeSlash: true)}";

        if (_s3.ForcePathStyle)
        {
            var encodedBucket = AwsSigV4Signer.UriEncode(_bucket, encodeSlash: true);
            var builder = new UriBuilder(_endpointUri)
            {
                Path = $"{basePath}/{encodedBucket}",
                Query = query,
                Fragment = "",
            };
            return builder.Uri;
        }
        else
        {
            var builder = new UriBuilder(_endpointUri)
            {
                Host = $"{_bucket}.{_endpointUri.Host}",
                Path = string.IsNullOrEmpty(basePath) ? "/" : basePath,
                Query = query,
                Fragment = "",
            };
            return builder.Uri;
        }
    }

    private async Task DeleteObjectKeyAsync(string objectKey, CancellationToken ct)
    {
        using var client = _clientFactory();
        await DeleteObjectKeyAsync(client, objectKey, ct);
    }

    private async Task DeleteObjectKeyAsync(HttpClient client, string objectKey, CancellationToken ct)
    {
        var objectUri = BuildObjectUri(objectKey);
        using var request = new HttpRequestMessage(HttpMethod.Delete, objectUri);
        AwsSigV4Signer.Sign(request, _accessKeyId, _secretAccessKey, _region, AwsSigV4Signer.EmptyPayloadHash, _clock.GetUtcNow());

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return;

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"S3 DELETE failed with HTTP {(int)response.StatusCode}.",
                inner: null,
                response.StatusCode);
        }
    }

    private static (List<string> Keys, bool IsTruncated, string? NextContinuationToken) ParseListObjectsV2(string xml)
    {
        var doc = XDocument.Parse(xml, LoadOptions.None);
        var root = doc.Root;
        if (root is null)
            return ([], false, null);

        var keys = root.Elements()
            .Where(e => e.Name.LocalName == "Contents")
            .Select(c => c.Elements().FirstOrDefault(e => e.Name.LocalName == "Key")?.Value)
            .Where(k => !string.IsNullOrEmpty(k))
            .Select(k => k!)
            .ToList();

        var isTruncatedText = root.Elements().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value;
        var isTruncated = string.Equals(isTruncatedText, "true", StringComparison.OrdinalIgnoreCase);
        var nextToken = root.Elements().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;

        return (keys, isTruncated, nextToken);
    }

    private static async Task<(Stream? Spool, long Size, string? Sha256)> SpoolAndHashAsync(
        Stream source,
        long maxBytes,
        CancellationToken ct)
    {
        Stream spool = new MemoryStream();
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[BufferSize];
            long size = 0;
            int read;

            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                size += read;
                if (size > maxBytes)
                {
                    await spool.DisposeAsync();
                    return (null, 0, null);
                }

                if (spool is MemoryStream ms && size > InMemoryThresholdBytes)
                {
                    spool = await PromoteToTempFileAsync(ms, ct);
                }

                hash.AppendData(buffer, 0, read);
                await spool.WriteAsync(buffer.AsMemory(0, read), ct);
            }

            await spool.FlushAsync(ct);
            var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
            return (spool, size, sha256);
        }
        catch
        {
            await spool.DisposeAsync();
            throw;
        }
    }

    private static async Task<Stream> SpoolSeekableReadStreamAsync(
        Stream source,
        long? contentLength,
        CancellationToken ct)
    {
        Stream spool = contentLength is > InMemoryThresholdBytes
            ? CreateTempFileStream()
            : new MemoryStream(contentLength is > 0 and <= InMemoryThresholdBytes ? (int)contentLength.Value : 0);

        try
        {
            var buffer = new byte[BufferSize];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (spool is MemoryStream ms && total > InMemoryThresholdBytes)
                {
                    spool = await PromoteToTempFileAsync(ms, ct);
                }

                await spool.WriteAsync(buffer.AsMemory(0, read), ct);
            }

            await spool.FlushAsync(ct);
            spool.Position = 0;
            return spool;
        }
        catch
        {
            await spool.DisposeAsync();
            throw;
        }
    }

    private static async Task<FileStream> PromoteToTempFileAsync(MemoryStream memory, CancellationToken ct)
    {
        var temp = CreateTempFileStream();
        try
        {
            memory.Position = 0;
            await memory.CopyToAsync(temp, ct);
            await memory.DisposeAsync();
            return temp;
        }
        catch
        {
            await temp.DisposeAsync();
            throw;
        }
    }

    private static FileStream CreateTempFileStream()
    {
        var path = Path.Combine(Path.GetTempPath(), $"meshstead-s3-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose,
            BufferSize = BufferSize,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerOnlyFile;

        return new FileStream(path, options);
    }

    private static void RequireValid(string? artifactId)
    {
        if (!ArtifactIds.IsValid(artifactId))
            throw new ArgumentException("Not a valid artifact id.", nameof(artifactId));
    }
}
