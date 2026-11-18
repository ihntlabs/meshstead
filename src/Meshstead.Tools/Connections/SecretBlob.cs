namespace Meshstead.Connections;

/// <summary>
/// A connection's secret as stored: the output of <see cref="SecretBox.Seal"/> (a data key wrapped by the secrets key, and the
/// secret sealed under that data key), one blob per <see cref="Connection"/>. Nothing here reads without the secrets key, and what
/// the payload is bound to (the connection's org, owner, id, kind, account and origins) is not stored in the blob but rebuilt from the
/// <see cref="Connection"/> that points at it, so a blob moved to another connection does not open. Read and written only by
/// <see cref="ConnectionStore"/>.
/// </summary>
public sealed class SecretBlob
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid Owner { get; set; }

    /// <summary>The 12-byte nonce the data key was wrapped with.</summary>
    public byte[] WrapNonce { get; set; } = [];

    /// <summary>The data key under the secrets key, with its tag.</summary>
    public byte[] WrappedDek { get; set; } = [];

    /// <summary>The 12-byte nonce the secret was sealed with.</summary>
    public byte[] PayloadNonce { get; set; } = [];

    /// <summary>The secret under the data key, bound to its connection by associated data, with its tag.</summary>
    public byte[] Payload { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    internal SealedSecret ToSealed() => new(WrapNonce, WrappedDek, PayloadNonce, Payload);
}
