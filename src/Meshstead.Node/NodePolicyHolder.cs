using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Thread-safe holder for the active immutable <see cref="NodePolicy"/> snapshot, allowing
/// <c>meshstead-node run --ui-bridge</c> to hot-reload <c>policy.json</c> safely across live runners.
/// </summary>
public sealed class NodePolicyHolder(NodePolicy initial)
{
    private NodePolicy _current = initial ?? throw new ArgumentNullException(nameof(initial));

    public NodePolicy Current => Volatile.Read(ref _current);

    public void Update(NodePolicy next)
    {
        ArgumentNullException.ThrowIfNull(next);
        Volatile.Write(ref _current, next);
    }
}
