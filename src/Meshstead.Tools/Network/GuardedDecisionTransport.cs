using Meshstead.Decisions;

namespace Meshstead.Tools;

/// <summary>
/// DNS-pinned production transport for System-One decision classifiers backed by <see cref="AdminGuardedConnector"/>.
/// Preserves explicit loopback and container host gateway aliases for local endpoints while refusing DNS rebinding
/// to metadata, link-local, reserved, and <see cref="GuardFloor"/> addresses.
/// </summary>
public sealed class GuardedDecisionTransport : IDecisionTransport, IDisposable
{
    private readonly Lazy<SocketsHttpHandler> _handler;
    private readonly Lazy<HttpMessageInvoker> _invoker;

    public GuardedDecisionTransport(IHostResolver resolver, GuardFloor floor)
    {
        var connector = new AdminGuardedConnector(resolver, floor);
        _handler = new(() => connector.CreateHandler(TimeSpan.FromSeconds(5)));
        _invoker = new(() => new HttpMessageInvoker(_handler.Value, disposeHandler: true));
    }

    /// <summary>The handler every decision classifier request goes through (exposed for tests).</summary>
    public SocketsHttpHandler Handler => _handler.Value;

    public HttpMessageInvoker Create() => _invoker.Value;

    public void Dispose()
    {
        if (_invoker.IsValueCreated) _invoker.Value.Dispose();
        else if (_handler.IsValueCreated) _handler.Value.Dispose();
    }
}
