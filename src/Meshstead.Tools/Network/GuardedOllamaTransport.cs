using Meshstead.Providers;

namespace Meshstead.Tools;

/// <summary>
/// DNS-pinned production transport for Ollama model management backed by <see cref="AdminGuardedConnector"/>.
/// Preserves explicit loopback and container host gateway aliases for local Ollama daemons while refusing DNS rebinding
/// to metadata, link-local, reserved, and <see cref="GuardFloor"/> addresses, and translates
/// <see cref="FetchRefusedException"/> into <see cref="OllamaConnectionRefusedException"/>.
/// </summary>
public sealed class GuardedOllamaTransport : IOllamaTransport, IDisposable
{
    private readonly Lazy<SocketsHttpHandler> _handler;
    private readonly Lazy<HttpMessageInvoker> _invoker;

    public GuardedOllamaTransport(IHostResolver resolver, GuardFloor floor)
        : this(new AdminGuardedConnector(resolver, floor))
    {
    }

    internal GuardedOllamaTransport(AdminGuardedConnector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        _handler = new(() => connector.CreateHandler(TimeSpan.FromSeconds(10)));
        _invoker = new(() => new HttpMessageInvoker(new RefusalTranslatingHandler(_handler.Value), disposeHandler: true));
    }

    /// <summary>The handler every Ollama management request goes through (exposed for tests).</summary>
    public SocketsHttpHandler Handler => _handler.Value;

    public HttpMessageInvoker Create() => _invoker.Value;

    public void Dispose()
    {
        if (_invoker.IsValueCreated) _invoker.Value.Dispose();
        else if (_handler.IsValueCreated) _handler.Value.Dispose();
    }

    private sealed class RefusalTranslatingHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return await base.SendAsync(request, cancellationToken);
            }
            catch (FetchRefusedException ex)
            {
                throw new OllamaConnectionRefusedException(ex.Message, ex);
            }
            catch (HttpRequestException ex) when (ex.InnerException is FetchRefusedException refused)
            {
                throw new OllamaConnectionRefusedException(refused.Message, refused);
            }
        }
    }
}
