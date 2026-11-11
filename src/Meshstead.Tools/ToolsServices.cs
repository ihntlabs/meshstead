using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

public static class ToolsServices
{
    /// <summary>
    /// Registers <see cref="ToolSettings"/> and the <see cref="ToolRegistry"/> (also as <see cref="IToolCatalog"/>),
    /// built from every <see cref="ITool"/> registered with the container. Tools are singletons and keep no scoped
    /// service; each call hands them the scope of the message being handled.
    /// </summary>
    public static IServiceCollection AddMeshsteadTools(this IServiceCollection services)
    {
        services.AddSingleton<ToolSettings>();
        services.AddSingleton(sp => new ToolRegistry(sp.GetServices<ITool>()));
        services.AddSingleton<IToolCatalog>(sp => sp.GetRequiredService<ToolRegistry>());
        return services;
    }
}
