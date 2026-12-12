namespace Meshstead.Artifacts.S3;

/// <summary>
/// Optional S3-compatible object storage configuration for chat artifacts (<c>Meshstead:Artifacts:S3:*</c>).
/// Works with MinIO, Cloudflare R2, Backblaze B2, Garage, and AWS S3. When all fields are left blank,
/// Meshstead uses the zero-config local filesystem store under <c>/data/artifacts</c>.
/// </summary>
public sealed class S3ArtifactSettings
{
    public const string Section = $"{ArtifactSettings.Section}:S3";

    /// <summary>Base HTTP(S) endpoint URL (e.g. <c>http://localhost:9000</c>, <c>https://s3.us-east-1.amazonaws.com</c>).</summary>
    public string? Endpoint { get; set; }

    /// <summary>Target bucket name.</summary>
    public string? Bucket { get; set; }

    /// <summary>AWS SigV4 signing region (default <c>us-east-1</c>; Cloudflare R2 accepts <c>auto</c> or <c>us-east-1</c>).</summary>
    public string Region { get; set; } = "us-east-1";

    /// <summary>Access key ID used in the SigV4 Credential scope.</summary>
    public string? AccessKeyId { get; set; }

    /// <summary>Secret access key used to derive the SigV4 signing key. Registered in <see cref="S3ArtifactKnownSecrets"/>.</summary>
    public string? SecretAccessKey { get; set; }

    /// <summary>Object key prefix under the bucket (default <c>artifacts</c>).</summary>
    public string KeyPrefix { get; set; } = "artifacts";

    /// <summary>
    /// Use path-style URLs (<c>{endpoint}/{bucket}/{key}</c>) instead of virtual-host style
    /// (<c>{scheme}://{bucket}.{host}/{key}</c>). Defaults to <c>true</c> for broad self-hosted compatibility
    /// (MinIO, Garage, R2, B2, and AWS S3).
    /// </summary>
    public bool ForcePathStyle { get; set; } = true;

    /// <summary>True when any S3 connection/credential setting is supplied.</summary>
    public bool HasAnySetting =>
        !string.IsNullOrWhiteSpace(Endpoint)
        || !string.IsNullOrWhiteSpace(Bucket)
        || !string.IsNullOrWhiteSpace(AccessKeyId)
        || !string.IsNullOrWhiteSpace(SecretAccessKey);

    /// <summary>True when S3 storage is configured (all required settings are present).</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Endpoint)
        && !string.IsNullOrWhiteSpace(Bucket)
        && !string.IsNullOrWhiteSpace(AccessKeyId)
        && !string.IsNullOrWhiteSpace(SecretAccessKey);

    /// <summary>Normalized key prefix with no leading or trailing slashes (may be empty).</summary>
    public string NormalizedKeyPrefix =>
        string.IsNullOrWhiteSpace(KeyPrefix) ? "" : KeyPrefix.Trim().Trim('/');

    /// <summary>
    /// Validates S3 settings when any S3 option is configured. Does nothing when S3 is unconfigured
    /// so zero-config local storage continues to start cleanly.
    /// </summary>
    public void Validate()
    {
        if (!HasAnySetting)
            return;

        if (string.IsNullOrWhiteSpace(Endpoint))
            throw new InvalidOperationException($"{Section}:{nameof(Endpoint)} must be set when S3 artifact storage is configured.");

        if (!Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out var endpointUri)
            || (endpointUri.Scheme != Uri.UriSchemeHttp && endpointUri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(endpointUri.UserInfo)
            || !string.IsNullOrEmpty(endpointUri.Query)
            || !string.IsNullOrEmpty(endpointUri.Fragment))
        {
            throw new InvalidOperationException(
                $"{Section}:{nameof(Endpoint)} must be a valid http:// or https:// base URL without credentials, query, or fragment.");
        }

        if (string.IsNullOrWhiteSpace(Bucket))
            throw new InvalidOperationException($"{Section}:{nameof(Bucket)} must be set when S3 artifact storage is configured.");

        var bucket = Bucket.Trim();
        if (bucket.Contains('/') || bucket.Contains('\\') || bucket.Contains("..", StringComparison.Ordinal)
            || bucket.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new InvalidOperationException($"{Section}:{nameof(Bucket)} contains invalid characters.");
        }

        if (string.IsNullOrWhiteSpace(Region) || Region.Trim().Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new InvalidOperationException($"{Section}:{nameof(Region)} must be a non-empty region name.");

        if (string.IsNullOrWhiteSpace(AccessKeyId) || AccessKeyId.Any(char.IsControl))
            throw new InvalidOperationException($"{Section}:{nameof(AccessKeyId)} must be set when S3 artifact storage is configured.");

        if (string.IsNullOrWhiteSpace(SecretAccessKey) || SecretAccessKey.Any(char.IsControl))
            throw new InvalidOperationException($"{Section}:{nameof(SecretAccessKey)} must be set when S3 artifact storage is configured.");

        if (!string.IsNullOrEmpty(KeyPrefix)
            && (KeyPrefix.Contains('\\') || KeyPrefix.Contains("..", StringComparison.Ordinal) || KeyPrefix.Any(char.IsControl)))
        {
            throw new InvalidOperationException($"{Section}:{nameof(KeyPrefix)} contains invalid characters.");
        }
    }
}
