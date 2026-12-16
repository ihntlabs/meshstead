using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.Plugins;

public class PluginCatalogAndOrgOptInTests
{
    private sealed class SamplePlugin(bool defaultEnabled = false) : IMeshsteadPlugin
    {
        public string Id => "sample_mod";
        public string Name => "Sample Module";
        public string Description => "Sample opt-in module.";
        public string Category => "Productivity";
        public bool DefaultEnabled => defaultEnabled;
        public IReadOnlyList<Type> Tools => [typeof(SampleTool)];
        public IReadOnlyList<Type> ConnectionKinds => [];
        public IReadOnlyList<string> OAuthAppIds => ["sample_oauth"];
    }

    private sealed class SampleTool : ITool
    {
        public ToolDefinition Definition { get; } = new("sample_tool", "Sample.", "{}", ToolEffect.Read, TimeSpan.FromSeconds(5));
        public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult<ApprovalNeed?>(null);
        public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok("ok", Visibility.Of(Scope.Org(ctx.Org))));
    }

    [Fact]
    public void organization_is_opt_in_by_default_and_toggles_cleanly()
    {
        var org = new Organization { Id = Guid.NewGuid(), Name = "Home", DisabledPlugins = ["home_assistant"] };

        org.IsPluginEnabled(null).ShouldBeTrue();
        org.IsPluginEnabled("").ShouldBeTrue();
        org.IsPluginEnabled("home_assistant").ShouldBeFalse();
        org.IsPluginEnabled("github").ShouldBeFalse();
        org.IsPluginEnabled("mail_calendar").ShouldBeFalse();

        org.SetPluginEnabled("GitHub", true);
        org.IsPluginEnabled("github").ShouldBeTrue();
        org.IsPluginEnabled("GITHUB").ShouldBeTrue();
        org.DisabledPlugins.ShouldBeNull();
        org.PluginsOptInVersion.ShouldBe(1);

        // Re-enabling the same id does not duplicate entries.
        org.SetPluginEnabled("github", true);
        org.EnabledPlugins.Count.ShouldBe(1);

        org.SetPluginEnabled("GITHUB", false);
        org.IsPluginEnabled("github").ShouldBeFalse();
        org.EnabledPlugins.ShouldBeEmpty();
    }

    [Fact]
    public void plugin_catalog_reads_self_describing_metadata_and_maps_oauth_apps()
    {
        var plugin = new SamplePlugin(defaultEnabled: false);
        var services = new ServiceCollection()
            .AddMeshsteadPlugin(plugin);

        var reg = services
            .Where(d => d.ServiceType == typeof(RegisteredPlugin) && d.ImplementationInstance is RegisteredPlugin)
            .Select(d => (RegisteredPlugin)d.ImplementationInstance!)
            .ShouldHaveSingleItem();
        var catalog = new PluginCatalog([reg], [new SampleTool()], []);

        catalog.TryGet("sample_mod", out var info).ShouldBeTrue();
        info.ShouldNotBeNull();
        info.Name.ShouldBe("Sample Module");
        info.Description.ShouldBe("Sample opt-in module.");
        info.Category.ShouldBe("Productivity");
        info.DefaultEnabled.ShouldBeFalse();
        info.ToolNames.ShouldBe(["sample_tool"]);
        info.OAuthAppIds.ShouldBe(["sample_oauth"]);

        catalog.PluginOfTool("sample_tool").ShouldBe("sample_mod");
        catalog.PluginOfOAuthApp("SAMPLE_OAUTH").ShouldBe("sample_mod");
    }
}
