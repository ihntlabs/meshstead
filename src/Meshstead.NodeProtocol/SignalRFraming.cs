using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.NodeProtocol;

public sealed record SignalRHandshakeRequest(string Protocol, int Version);
public sealed record SignalRHandshakeResponse(string? Error);

public sealed record SignalRMessageEnvelope(
    int Type,
    string? InvocationId = null,
    string? Target = null,
    JsonElement[]? Arguments = null,
    JsonElement? Result = null,
    string? Error = null,
    bool? AllowReconnect = null);

public sealed record SignalRHelloInvocation(
    int Type,
    string Target,
    NodeHello[] Arguments);

public sealed record SignalRToolStatusInvocation(
    int Type,
    string Target,
    NodeToolStatusUpdate[] Arguments);

public sealed record SignalRToolChunkInvocation(
    int Type,
    string Target,
    NodeToolChunk[] Arguments);

public sealed record SignalRToolResultInvocation(
    int Type,
    string Target,
    NodeToolResponse[] Arguments);

public sealed record SignalRAcpEventInvocation(
    int Type,
    string Target,
    NodeAcpStreamEvent[] Arguments);

public sealed record SignalRAcpPermissionDecisionInvocation(
    int Type,
    string Target,
    NodeAcpPermissionDecision[] Arguments);

public sealed record SignalRAcpLoopbackToolCallInvocation(
    int Type,
    string Target,
    NodeAcpLoopbackToolCallRequest[] Arguments);

public sealed record SignalRAcpLoopbackToolResultInvocation(
    int Type,
    string Target,
    NodeAcpLoopbackToolCallResult[] Arguments);

public sealed record SignalRPingFrame(int Type);

/// <summary>
/// SignalR JSON Hub Protocol v1 framing (<c>0x1E</c> record-separator delimited frames),
/// using source-generated JSON so <c>Meshstead.Node</c> compiles cleanly with NativeAOT and zero extra packages.
/// </summary>
public static class SignalRFraming
{
    public const byte RecordSeparator = 0x1E;

    public const int TypeInvocation = 1;
    public const int TypeStreamItem = 2;
    public const int TypeCompletion = 3;
    public const int TypeStreamInvocation = 4;
    public const int TypeCancelInvocation = 5;
    public const int TypePing = 6;
    public const int TypeClose = 7;

    private static readonly byte[] HandshakeBytes =
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRHandshakeRequest("json", 1),
            NodeProtocolJsonContext.Default.SignalRHandshakeRequest));

    private static readonly byte[] PingBytes =
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRPingFrame(TypePing),
            NodeProtocolJsonContext.Default.SignalRPingFrame));

    public static ReadOnlyMemory<byte> HandshakeFrame => HandshakeBytes;
    public static ReadOnlyMemory<byte> PingFrame => PingBytes;

    public static byte[] EncodeHello(NodeHello hello) =>
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRHelloInvocation(TypeInvocation, NodeHubMethods.Hello, [hello]),
            NodeProtocolJsonContext.Default.SignalRHelloInvocation));

    public static byte[] EncodeToolStatus(NodeToolStatusUpdate update) =>
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRToolStatusInvocation(TypeInvocation, NodeHubMethods.ReportToolStatus, [update]),
            NodeProtocolJsonContext.Default.SignalRToolStatusInvocation));

    public static byte[] EncodeToolChunk(NodeToolChunk chunk) =>
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRToolChunkInvocation(TypeInvocation, NodeHubMethods.ReportToolChunk, [chunk]),
            NodeProtocolJsonContext.Default.SignalRToolChunkInvocation));

    public static byte[] EncodeToolResult(NodeToolResponse response) =>
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRToolResultInvocation(TypeInvocation, NodeHubMethods.ReportToolResult, [response]),
            NodeProtocolJsonContext.Default.SignalRToolResultInvocation));

    public static byte[] EncodeAcpEvent(NodeAcpStreamEvent acpEvent) =>
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRAcpEventInvocation(TypeInvocation, NodeHubMethods.ReportAcpEvent, [acpEvent]),
            NodeProtocolJsonContext.Default.SignalRAcpEventInvocation));

    public static byte[] EncodeAcpPermissionDecision(NodeAcpPermissionDecision decision) =>
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRAcpPermissionDecisionInvocation(TypeInvocation, NodeHubMethods.DeliverAcpPermissionDecision, [decision]),
            NodeProtocolJsonContext.Default.SignalRAcpPermissionDecisionInvocation));

    public static bool TryReadAcpPermissionDecision(SignalRMessageEnvelope envelope, out NodeAcpPermissionDecision? decision) =>
        TryReadFirstArg(envelope, NodeProtocolJsonContext.Default.NodeAcpPermissionDecision, out decision);

    public static byte[] EncodeAcpLoopbackToolCall(NodeAcpLoopbackToolCallRequest request) =>
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRAcpLoopbackToolCallInvocation(TypeInvocation, NodeHubMethods.InvokeAcpLoopbackTool, [request]),
            NodeProtocolJsonContext.Default.SignalRAcpLoopbackToolCallInvocation));

    public static byte[] EncodeAcpLoopbackToolResult(NodeAcpLoopbackToolCallResult result) =>
        EncodeBytes(JsonSerializer.SerializeToUtf8Bytes(
            new SignalRAcpLoopbackToolResultInvocation(TypeInvocation, NodeHubMethods.DeliverAcpLoopbackToolResult, [result]),
            NodeProtocolJsonContext.Default.SignalRAcpLoopbackToolResultInvocation));

    public static bool TryReadAcpLoopbackToolResult(SignalRMessageEnvelope envelope, out NodeAcpLoopbackToolCallResult? result) =>
        TryReadFirstArg(envelope, NodeProtocolJsonContext.Default.NodeAcpLoopbackToolCallResult, out result);

    public static byte[] EncodeBytes(ReadOnlySpan<byte> jsonPayload)
    {
        if (jsonPayload.Length + 1 > NodeLimits.MaxHubFrameBytes)
            throw new InvalidOperationException($"SignalR frame exceeds maximum size of {NodeLimits.MaxHubFrameBytes} bytes.");

        var framed = new byte[jsonPayload.Length + 1];
        jsonPayload.CopyTo(framed);
        framed[^1] = RecordSeparator;
        return framed;
    }

    /// <summary>Splits a buffer on <c>0x1E</c>, returning complete JSON payloads and leaving any trailing partial frame in <paramref name="remainder"/>.</summary>
    public static List<byte[]> SplitFrames(ReadOnlySpan<byte> buffer, out byte[] remainder)
    {
        var frames = new List<byte[]>();
        var start = 0;
        for (var i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != RecordSeparator) continue;
            var slice = buffer[start..i];
            if (slice.Length > NodeLimits.MaxHubFrameBytes)
                throw new InvalidOperationException($"Incoming SignalR frame exceeds {NodeLimits.MaxHubFrameBytes} bytes.");
            if (slice.Length > 0)
                frames.Add(slice.ToArray());
            start = i + 1;
        }

        remainder = start < buffer.Length ? buffer[start..].ToArray() : [];
        if (remainder.Length > NodeLimits.MaxHubFrameBytes)
            throw new InvalidOperationException($"Incomplete SignalR frame exceeds {NodeLimits.MaxHubFrameBytes} bytes.");
        return frames;
    }

    public static bool TryParseHandshakeResponse(ReadOnlySpan<byte> json, out string? error)
    {
        error = null;
        try
        {
            var resp = JsonSerializer.Deserialize(json, NodeProtocolJsonContext.Default.SignalRHandshakeResponse);
            if (resp is null)
            {
                error = "Empty SignalR handshake response.";
                return false;
            }
            error = resp.Error;
            return string.IsNullOrEmpty(resp.Error);
        }
        catch (JsonException ex)
        {
            error = $"Invalid SignalR handshake response: {ex.Message}";
            return false;
        }
    }

    public static SignalRMessageEnvelope? ParseEnvelope(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize(json, NodeProtocolJsonContext.Default.SignalRMessageEnvelope);

    public static bool TryReadFirstArg<T>(SignalRMessageEnvelope envelope, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, out T? value)
    {
        value = default;
        if (envelope.Arguments is not { Length: >= 1 }) return false;
        try
        {
            value = envelope.Arguments[0].Deserialize(typeInfo);
            return value is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
