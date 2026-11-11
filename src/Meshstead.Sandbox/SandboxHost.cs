namespace Meshstead.Sandbox;

public static class SandboxHost
{
    public static WebApplicationBuilder CreateBuilder(string[] args) => WebApplication.CreateBuilder(args);

    public static void Configure(WebApplication app)
    {
        app.MapGet("/health", () => "ok");
    }
}
