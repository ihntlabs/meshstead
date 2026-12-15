using System.Text.Json;
using Meshstead.Devices;
using Meshstead.Mcp;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Devices;

public sealed class DeviceMcpToolTests
{
    [Fact]
    public void build_tool_name_normalizes_and_caps_at_64_chars_with_deterministic_hash()
    {
        DeviceMcpNaming.BuildToolName("blender", "get_scene_info")
            .ShouldBe("device_mcp_blender_get_scene_info");

        DeviceMcpNaming.BuildToolName("my-app", "Render.Viewport-PNG")
            .ShouldBe("device_mcp_my_app_render_viewport_png");

        var longRemote = "extremely_long_remote_tool_name_that_exceeds_sixty_four_characters_easily";
        var first = DeviceMcpNaming.BuildToolName("blender", longRemote);
        var second = DeviceMcpNaming.BuildToolName("blender", longRemote);

        first.Length.ShouldBeLessThanOrEqualTo(64);
        first.ShouldStartWith("device_mcp_blender_");
        first.ShouldBe(second);
        first.ShouldNotBe(DeviceMcpNaming.BuildToolName("blender", longRemote + "_v2"));
    }

    [Fact]
    public void build_parameters_schema_injects_optional_device_only_when_requested()
    {
        var baseSchema = """{"type":"object","properties":{"object_name":{"type":"string"}},"required":["object_name"]}""";

        var single = DeviceMcpNaming.BuildParametersSchema(baseSchema, includeDeviceSelector: false);
        using (var doc = JsonDocument.Parse(single))
        {
            doc.RootElement.GetProperty("properties").TryGetProperty("device", out _).ShouldBeFalse();
            doc.RootElement.GetProperty("properties").TryGetProperty("object_name", out _).ShouldBeTrue();
        }

        var multi = DeviceMcpNaming.BuildParametersSchema(baseSchema, includeDeviceSelector: true);
        using (var doc = JsonDocument.Parse(multi))
        {
            var props = doc.RootElement.GetProperty("properties");
            props.TryGetProperty("device", out var devProp).ShouldBeTrue();
            devProp.GetProperty("type").GetString().ShouldBe("string");
            props.TryGetProperty("object_name", out _).ShouldBeTrue();
        }
    }

    [Fact]
    public void build_tool_definition_enforces_role_split_effect_rules()
    {
        var destructiveSpec = new NodeBridgeMcpToolInfo("delete_mesh", "Delete mesh", "{}", ReadOnlyHint: false, DestructiveHint: true);
        var readSpec = new NodeBridgeMcpToolInfo("get_scene", "Get scene", "{}", ReadOnlyHint: true, DestructiveHint: false);

        var leaseServer = new NodeBridgeMcpServerInfo("blender", "Blender", "Lease");
        var askServer = new NodeBridgeMcpServerInfo("blender", "Blender", "Ask");
        var allowServer = new NodeBridgeMcpServerInfo("blender", "Blender", "Allow");

        // Ask/Lease: local node owns approval dialog, so Effect is Write (not Destructive) to skip server card.
        DeviceMcpNaming.BuildToolDefinition(leaseServer, destructiveSpec).Effect.ShouldBe(ToolEffect.Write);
        DeviceMcpNaming.BuildToolDefinition(askServer, destructiveSpec).Effect.ShouldBe(ToolEffect.Write);

        // Allow + DestructiveHint: server still shows destructive approval card.
        DeviceMcpNaming.BuildToolDefinition(allowServer, destructiveSpec).Effect.ShouldBe(ToolEffect.Destructive);

        // ReadOnlyHint: Read.
        DeviceMcpNaming.BuildToolDefinition(allowServer, readSpec).Effect.ShouldBe(ToolEffect.Read);
    }

    [Fact]
    public void unified_tool_folding_folds_device_mcp_tools_and_includes_summary()
    {
        var server = new NodeBridgeMcpServerInfo("blender", "Blender", "Lease");
        var mcpTools = Enumerable.Range(1, 15)
            .Select(i => DeviceMcpNaming.BuildToolDefinition(server, new NodeBridgeMcpToolInfo($"op_{i}", $"Op {i}", "{}")))
            .ToList();

        var baseTools = new List<ToolDefinition>
        {
            new("device_status", "Status", "{}", ToolEffect.Read, TimeSpan.FromSeconds(10), Group: ToolGroups.Device),
        };
        var toolSearch = new ToolDefinition("tool_search", "Search", "{}", ToolEffect.Read, TimeSpan.FromSeconds(10));

        var fold = UnifiedToolFolding.Fold(
            baseTools,
            mcpServers: [],
            mcpTicked: mcpTools,
            steps: [],
            windowTokens: 128_000,
            settings: new CompactionSettings { EnableMcpToolFolding = true, McpFoldMinTools = 12 },
            toolSearchTool: toolSearch,
            extraMcpServerSummaries: [new McpServerSummary("blender", "Blender", mcpTools.Count)]);

        fold.Folded.ShouldBeTrue();
        fold.DeferredMcpCount.ShouldBe(15);
        fold.OfferedTools.Any(t => t.Name == "tool_search").ShouldBeTrue();
        fold.OfferedTools.Any(t => t.Name.StartsWith("device_mcp_blender_", StringComparison.Ordinal)).ShouldBeFalse();
        fold.TailNote.ShouldNotBeNull();
        fold.TailNote.ShouldContain("Blender");
    }
}
