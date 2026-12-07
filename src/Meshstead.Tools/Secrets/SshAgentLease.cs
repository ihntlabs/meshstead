using Meshstead.Secrets;

namespace Meshstead.Tools;

/// <summary>
/// A single command's live in-memory SSH signing lease held exclusively inside <c>core</c> memory.
/// Private key bytes never enter the sandbox or run request; <see cref="Dispose"/> zeros/disposes all signers.
/// </summary>
public sealed class SshAgentLease : IDisposable
{
    private readonly object _gate = new();
    private readonly List<SshSignerKey> _keys;
    private bool _disposed;

    public SshAgentLease(IReadOnlyList<SshSignerKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        _keys = [.. keys];
    }

    public Guid LeaseId { get; } = Guid.NewGuid();

    public string VirtualHost => SshAgentBroker.HostFor(LeaseId);

    public bool Live
    {
        get { lock (_gate) return !_disposed; }
    }

    internal IReadOnlyList<(byte[] PublicKeyBlob, string Comment)> ListIdentities()
    {
        lock (_gate)
        {
            if (_disposed) return [];
            var result = new List<(byte[] PublicKeyBlob, string Comment)>(_keys.Count);
            foreach (var key in _keys)
                result.Add((key.PublicKeyBlob, key.Comment));
            return result;
        }
    }

    internal byte[]? Sign(ReadOnlySpan<byte> keyBlob, ReadOnlySpan<byte> data, uint flags)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            foreach (var key in _keys)
            {
                if (key.PublicKeyBlob.AsSpan().SequenceEqual(keyBlob))
                    return key.Sign(data, flags);
            }
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var key in _keys)
                key.Dispose();
            _keys.Clear();
        }
    }

    public override string ToString() => $"SshAgentLease({LeaseId:N})";
}
