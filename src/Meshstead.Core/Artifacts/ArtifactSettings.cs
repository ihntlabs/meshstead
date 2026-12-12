using Meshstead.Artifacts.S3;

namespace Meshstead.Artifacts;

/// <summary>
/// Where the bytes of files shared into chats are kept, and how much of them one file, one turn and one chat may hold
/// (<c>Meshstead:Artifacts:*</c>). Read once at startup and checked by <see cref="Validate"/>, so a bad value stops the
/// host from starting instead of surfacing on the first share.
/// </summary>
public sealed class ArtifactSettings
{
    /// <summary>The configuration section these settings are read from.</summary>
    public const string Section = "Meshstead:Artifacts";

    /// <summary>
    /// The most one file may be. It may not exceed 104,857,600 bytes (100 MiB), the sandbox's export cap: that figure is
    /// repeated here because Core does not reference the sandbox protocol, and the tests of both pin it.
    /// </summary>
    public const long MaxFileBytesCeiling = 104_857_600;

    /// <summary>The folder the files live under, one folder per chat. Null until the host fills in its default.</summary>
    public string? Root { get; set; }

    /// <summary>The most one file may be, in bytes (default 25 MB).</summary>
    public long MaxFileBytes { get; set; } = 26_214_400;

    /// <summary>The most files one turn may share (default 10).</summary>
    public int MaxFilesPerTurn { get; set; } = 10;

    /// <summary>The most all of one chat's files may add up to, in bytes (default 500 MB).</summary>
    public long MaxThreadBytes { get; set; } = 524_288_000;

    /// <summary>The most one user-uploaded chat attachment may be, in bytes (default 10 MiB).</summary>
    public long MaxUploadBytes { get; set; } = 10_485_760;

    /// <summary>The most attachments one chat message may carry (default 5).</summary>
    public int MaxAttachmentsPerMessage { get; set; } = 5;

    /// <summary>The most total inline attachment bytes sent to a model in one prompt (default 10 MiB).</summary>
    public long MaxPromptAttachmentBytes { get; set; } = 10_485_760;

    /// <summary>The most recent attachments kept inline as binary content in one prompt before older ones are omitted (default 6).</summary>
    public int MaxPromptAttachments { get; set; } = 6;

    /// <summary>Optional S3-compatible object storage settings (<c>Meshstead:Artifacts:S3:*</c>).</summary>
    public S3ArtifactSettings S3 { get; set; } = new();

    /// <summary>True when optional S3-compatible artifact storage is configured; false uses local filesystem storage.</summary>
    public bool IsS3Configured => S3.IsConfigured;

    /// <summary>Throws <see cref="InvalidOperationException"/>, naming the setting, when a limit is not a positive number or the file limit passes the export cap.</summary>
    public void Validate()
    {
        if (MaxFileBytes <= 0)
        {
            throw new InvalidOperationException($"{Section}:{nameof(MaxFileBytes)} must be greater than zero.");
        }

        if (MaxFileBytes > MaxFileBytesCeiling)
        {
            throw new InvalidOperationException(
                $"{Section}:{nameof(MaxFileBytes)} may not exceed {MaxFileBytesCeiling} bytes (the sandbox's export cap).");
        }

        if (MaxFilesPerTurn <= 0)
        {
            throw new InvalidOperationException($"{Section}:{nameof(MaxFilesPerTurn)} must be greater than zero.");
        }

        if (MaxThreadBytes <= 0)
        {
            throw new InvalidOperationException($"{Section}:{nameof(MaxThreadBytes)} must be greater than zero.");
        }

        if (MaxUploadBytes <= 0 || MaxUploadBytes > MaxFileBytes)
        {
            throw new InvalidOperationException($"{Section}:{nameof(MaxUploadBytes)} must be between 1 and {nameof(MaxFileBytes)}.");
        }

        if (MaxAttachmentsPerMessage <= 0)
        {
            throw new InvalidOperationException($"{Section}:{nameof(MaxAttachmentsPerMessage)} must be greater than zero.");
        }

        if (MaxPromptAttachmentBytes <= 0)
        {
            throw new InvalidOperationException($"{Section}:{nameof(MaxPromptAttachmentBytes)} must be greater than zero.");
        }

        if (MaxPromptAttachments <= 0)
        {
            throw new InvalidOperationException($"{Section}:{nameof(MaxPromptAttachments)} must be greater than zero.");
        }

        S3.Validate();
    }
}
