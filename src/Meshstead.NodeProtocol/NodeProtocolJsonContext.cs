using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.NodeProtocol;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(NodeCuaPosture))]
[JsonSerializable(typeof(NodeDeviceProfile))]
[JsonSerializable(typeof(NodeLocalMcpPosture))]
[JsonSerializable(typeof(NodeLocalMcpTransport))]
[JsonSerializable(typeof(LocalMcpServerConfig))]
[JsonSerializable(typeof(List<LocalMcpServerConfig>))]
[JsonSerializable(typeof(LanBridgeHomeAssistantConfig))]
[JsonSerializable(typeof(LanBridgePolicyConfig))]
[JsonSerializable(typeof(NodeAdvertisedMcpTool))]
[JsonSerializable(typeof(NodeAdvertisedMcpServer))]
[JsonSerializable(typeof(IReadOnlyList<NodeAdvertisedMcpServer>))]
[JsonSerializable(typeof(List<NodeAdvertisedMcpServer>))]
[JsonSerializable(typeof(NodeBridgeServiceInfo))]
[JsonSerializable(typeof(IReadOnlyList<NodeBridgeServiceInfo>))]
[JsonSerializable(typeof(List<NodeBridgeServiceInfo>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, DateTimeOffset>))]
[JsonSerializable(typeof(Dictionary<string, DateTimeOffset>))]
[JsonSerializable(typeof(NodePosture))]
[JsonSerializable(typeof(NodeHello))]
[JsonSerializable(typeof(NodeToolRequest))]
[JsonSerializable(typeof(NodeToolStatusUpdate))]
[JsonSerializable(typeof(NodeToolChunk))]
[JsonSerializable(typeof(NodeToolResponse))]
[JsonSerializable(typeof(NodeCancelRequest))]
[JsonSerializable(typeof(NodePairExchangeRequest))]
[JsonSerializable(typeof(NodePairExchangeResponse))]
[JsonSerializable(typeof(NodePolicyConfig))]
[JsonSerializable(typeof(NodeApprovalPrompt))]
[JsonSerializable(typeof(NodeDaemonStatus))]
[JsonSerializable(typeof(NodeControlCommand))]
[JsonSerializable(typeof(NodeControlReply))]
[JsonSerializable(typeof(LocalMcpPreset))]
[JsonSerializable(typeof(IReadOnlyList<LocalMcpPreset>))]
[JsonSerializable(typeof(List<LocalMcpPreset>))]
[JsonSerializable(typeof(McpDoctorCheck))]
[JsonSerializable(typeof(IReadOnlyList<McpDoctorCheck>))]
[JsonSerializable(typeof(List<McpDoctorCheck>))]
[JsonSerializable(typeof(UiBridgeCommand))]
[JsonSerializable(typeof(UiBridgeEvent))]
[JsonSerializable(typeof(DeviceListFilesArgs))]
[JsonSerializable(typeof(DeviceReadFileArgs))]
[JsonSerializable(typeof(DeviceEditFileArgs))]
[JsonSerializable(typeof(DeviceWriteFileArgs))]
[JsonSerializable(typeof(DeviceExecArgs))]
[JsonSerializable(typeof(DeviceScreenshotArgs))]
[JsonSerializable(typeof(DeviceCuaArgs))]
[JsonSerializable(typeof(McpClientCapabilities))]
[JsonSerializable(typeof(McpClientInfo))]
[JsonSerializable(typeof(McpInitializeParams))]
[JsonSerializable(typeof(McpInitializeRequest))]
[JsonSerializable(typeof(McpNotification))]
[JsonSerializable(typeof(McpSimpleRequest))]
[JsonSerializable(typeof(McpToolsListParams))]
[JsonSerializable(typeof(McpToolsListRequest))]
[JsonSerializable(typeof(McpToolAnnotations))]
[JsonSerializable(typeof(McpToolCallParams))]
[JsonSerializable(typeof(McpToolCallRequest))]
[JsonSerializable(typeof(McpJsonRpcError))]
[JsonSerializable(typeof(McpJsonRpcResponse))]
[JsonSerializable(typeof(McpToolDescriptor))]
[JsonSerializable(typeof(McpToolsListResult))]
[JsonSerializable(typeof(McpContentItem))]
[JsonSerializable(typeof(McpToolCallResult))]
[JsonSerializable(typeof(SignalRHandshakeRequest))]
[JsonSerializable(typeof(SignalRHandshakeResponse))]
[JsonSerializable(typeof(SignalRMessageEnvelope))]
[JsonSerializable(typeof(SignalRHelloInvocation))]
[JsonSerializable(typeof(SignalRToolStatusInvocation))]
[JsonSerializable(typeof(SignalRToolChunkInvocation))]
[JsonSerializable(typeof(SignalRToolResultInvocation))]
[JsonSerializable(typeof(SignalRPingFrame))]
public sealed partial class NodeProtocolJsonContext : JsonSerializerContext
{
    private static readonly JsonSerializerOptions IndentedOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        TypeInfoResolver = Default,
    };

    public static NodeProtocolJsonContext Indented { get; } = new(IndentedOptions);
}
