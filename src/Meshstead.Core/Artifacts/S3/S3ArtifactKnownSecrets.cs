using Meshstead.Secrets;

namespace Meshstead.Artifacts.S3;

/// <summary>
/// Exposes the configured S3 artifact store secret access key to <see cref="IKnownSecrets"/>
/// so prompts, tool outputs, logs, and URLs never leak it.
/// </summary>
public sealed class S3ArtifactKnownSecrets(ArtifactSettings settings) : IKnownSecrets
{
    public int ContentFloor => SecretForms.ContentMinLength;

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        if (settings.IsS3Configured && !string.IsNullOrEmpty(settings.S3.SecretAccessKey))
            return Task.FromResult<IReadOnlyList<string>>([settings.S3.SecretAccessKey]);

        return Task.FromResult<IReadOnlyList<string>>([]);
    }
}
