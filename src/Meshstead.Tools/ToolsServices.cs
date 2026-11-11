using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meshstead.Tools;

public static class ToolsServices
{
    /// <summary>
    /// Registers <see cref="ToolSettings"/> and the <see cref="ToolRegistry"/> (also as <see cref="IToolCatalog"/>),
    /// built from every <see cref="ITool"/> registered with the container. Tools are singletons and keep no scoped
    /// service; each call hands them the scope of the message being handled.
    /// Also registers the built-in tools, <c>current_time</c> and <c>web_fetch</c>, with what <c>web_fetch</c> needs:
    /// its settings from <c>Meshstead:Tools:WebFetch</c>, DNS lookups, and its guarded transport.
    /// </summary>
    public static IServiceCollection AddMeshsteadTools(this IServiceCollection services)
    {
        services.AddSingleton<ToolSettings>();
        services.AddSingleton(sp => new ToolRegistry(sp.GetServices<ITool>()));
        services.AddSingleton<IToolCatalog>(sp => sp.GetRequiredService<ToolRegistry>());

        services.AddOptions<WebFetchOptions>().BindConfiguration(WebFetchOptions.Section);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IHostResolver, DnsHostResolver>();
        services.TryAddSingleton<IWebFetchTransport, WebFetchTransport>();
        services.AddSingleton<ITool, CurrentTimeTool>();
        services.AddSingleton<ITool, WebFetchTool>();
        return services;
    }
}
