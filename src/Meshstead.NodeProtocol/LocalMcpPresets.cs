namespace Meshstead.NodeProtocol;

/// <summary>Catalog entry for a one-click or guided local app MCP server preset.</summary>
public sealed record LocalMcpPreset(
    string Id,
    string Name,
    string Description,
    NodeLocalMcpTransport Transport,
    string? Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> DefaultEnv,
    NodeLocalMcpPosture DefaultPosture,
    int DefaultLeaseMinutes,
    bool VisionOnly = false,
    bool Featured = false)
{
    public LocalMcpServerConfig ToConfig(string? slugOverride = null) => new()
    {
        Slug = string.IsNullOrWhiteSpace(slugOverride) ? Id : slugOverride.Trim().ToLowerInvariant(),
        Name = Name,
        Preset = Id,
        Transport = Transport,
        Command = Command,
        Args = [.. Args],
        Env = new Dictionary<string, string>(DefaultEnv, StringComparer.Ordinal),
        Posture = DefaultPosture,
        LeaseMinutes = DefaultLeaseMinutes,
        VisionOnly = VisionOnly,
    };
}

/// <summary>Shared catalog of local application MCP server presets (featured: Blender).</summary>
public static class LocalMcpPresets
{
    public static readonly LocalMcpPreset Blender = new(
        Id: "blender",
        Name: "Blender",
        Description: "3D modeling, scene inspection, materials, and viewport rendering via blender-mcp.",
        Transport: NodeLocalMcpTransport.Stdio,
        Command: "uvx",
        Args: ["blender-mcp"],
        DefaultEnv: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BLENDER_HOST"] = "localhost",
            ["BLENDER_PORT"] = "9876",
        },
        DefaultPosture: NodeLocalMcpPosture.Lease,
        DefaultLeaseMinutes: 10,
        VisionOnly: false,
        Featured: true);

    public static readonly LocalMcpPreset Godot = new(
        Id: "godot",
        Name: "Godot",
        Description: "Godot Engine scene tree, GDScript, and project tooling via godot-mcp.",
        Transport: NodeLocalMcpTransport.Stdio,
        Command: "npx",
        Args: ["-y", "godot-mcp"],
        DefaultEnv: new Dictionary<string, string>(StringComparer.Ordinal),
        DefaultPosture: NodeLocalMcpPosture.Lease,
        DefaultLeaseMinutes: 10);

    public static readonly LocalMcpPreset Unity = new(
        Id: "unity",
        Name: "Unity",
        Description: "Unity Editor scene, asset, and playmode control via local MCP bridge.",
        Transport: NodeLocalMcpTransport.Http,
        Command: null,
        Args: [],
        DefaultEnv: new Dictionary<string, string>(StringComparer.Ordinal),
        DefaultPosture: NodeLocalMcpPosture.Lease,
        DefaultLeaseMinutes: 10);

    public static readonly LocalMcpPreset FreeCad = new(
        Id: "freecad",
        Name: "FreeCAD",
        Description: "Parametric CAD modeling and geometry export via FreeCAD MCP.",
        Transport: NodeLocalMcpTransport.Stdio,
        Command: "uvx",
        Args: ["freecad-mcp"],
        DefaultEnv: new Dictionary<string, string>(StringComparer.Ordinal),
        DefaultPosture: NodeLocalMcpPosture.Lease,
        DefaultLeaseMinutes: 10);

    public static readonly LocalMcpPreset Ableton = new(
        Id: "ableton",
        Name: "Ableton Live",
        Description: "DAW session, track, and MIDI/clip control via ableton-mcp.",
        Transport: NodeLocalMcpTransport.Stdio,
        Command: "uvx",
        Args: ["ableton-mcp"],
        DefaultEnv: new Dictionary<string, string>(StringComparer.Ordinal),
        DefaultPosture: NodeLocalMcpPosture.Lease,
        DefaultLeaseMinutes: 10);

    public static readonly LocalMcpPreset Custom = new(
        Id: "custom",
        Name: "Custom MCP Server",
        Description: "User-configured local stdio or loopback Streamable HTTP MCP server.",
        Transport: NodeLocalMcpTransport.Stdio,
        Command: null,
        Args: [],
        DefaultEnv: new Dictionary<string, string>(StringComparer.Ordinal),
        DefaultPosture: NodeLocalMcpPosture.Ask,
        DefaultLeaseMinutes: NodeLimits.DefaultMcpLeaseMinutes);

    /// <summary>Ordered presets catalog with <see cref="Blender"/> featured first.</summary>
    public static IReadOnlyList<LocalMcpPreset> All { get; } =
    [
        Blender,
        Godot,
        Unity,
        FreeCad,
        Ableton,
        Custom,
    ];

    public static LocalMcpPreset? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var trimmed = id.Trim();
        foreach (var preset in All)
        {
            if (string.Equals(preset.Id, trimmed, StringComparison.OrdinalIgnoreCase))
                return preset;
        }
        return null;
    }
}
