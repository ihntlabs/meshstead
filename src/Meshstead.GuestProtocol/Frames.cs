using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meshstead.GuestProtocol;

/// <summary>
/// The frames of the guest protocol: <c>[type:1][length:4, big-endian][payload]</c>. One connection carries one request.
/// <list type="bullet">
/// <item>Host to guest: <see cref="Hello"/> (the boot's secret; the first of a boot binds the agent), <see cref="Auth"/> (the
/// secret: the first frame of every later connection), <see cref="Exec"/> (JSON, <see cref="ExecRequest"/>), <see cref="Stdin"/>,
/// <see cref="StdinEnd"/>, <see cref="TcpConnect"/> (2-byte big-endian port).</item>
/// <item>Guest to host: <see cref="Hello"/> (the reply: <see cref="GuestHello"/>), <see cref="Stdout"/>, <see cref="Stderr"/>,
/// <see cref="Exit"/> (an int), <see cref="Error"/> (an int, <see cref="GuestError"/>), <see cref="TcpConnected"/>.</item>
/// </list>
/// </summary>
public enum FrameType : byte
{
    Hello = 1,
    Auth = 2,
    Exec = 3,
    Stdin = 4,
    StdinEnd = 5,
    Stdout = 6,
    Stderr = 7,
    Exit = 8,
    Error = 9,
    TcpConnect = 10,
    TcpConnected = 11,
}

/// <summary>Who sent a frame: each side accepts only the other side's frames, each within its limit.</summary>
public enum Sender { Host, Guest }

/// <summary>What an <see cref="FrameType.Error"/> frame says. Nothing else is ever said about a failure.</summary>
public enum GuestError
{
    /// <summary>A <see cref="FrameType.Hello"/> after this boot's first: the agent is bound to another secret.</summary>
    AlreadyBound = 1,
    /// <summary>An <see cref="FrameType.Exec"/> that is not a valid request.</summary>
    BadRequest = 2,
    /// <summary>The command could not be started.</summary>
    StartFailed = 3,
    /// <summary>The guest could not connect to the requested loopback TCP port.</summary>
    ConnectFailed = 4,
    /// <summary>The requested TCP port is reserved and cannot be tunnelled.</summary>
    PortRefused = 5,
}

/// <summary>Whether the guest could mount its workspace disk (<c>/dev/vdb</c>). An unmountable one is reported, never repaired.</summary>
public enum WorkspaceState : byte { Ok = 0, Unmountable = 1 }

/// <summary>The guest agent's reply to the Hello that bound it: its protocol version and its workspace.</summary>
public readonly record struct GuestHello(int Protocol, WorkspaceState Workspace)
{
    public const int Bytes = 5;

    public byte[] Encode()
    {
        var bytes = new byte[Bytes];
        BinaryPrimitives.WriteInt32BigEndian(bytes, Protocol);
        bytes[4] = (byte)Workspace;
        return bytes;
    }

    public static GuestHello Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != Bytes || payload[4] > (byte)WorkspaceState.Unmountable)
            throw new GuestProtocolException("The guest's Hello is malformed.");
        return new GuestHello(BinaryPrimitives.ReadInt32BigEndian(payload), (WorkspaceState)payload[4]);
    }
}

/// <summary>A frame the protocol does not allow: an unknown type, a type the sender may not send, or a wrong length.</summary>
public sealed class GuestProtocolException(string message) : IOException(message);

public readonly record struct Frame(FrameType Type, byte[] Payload)
{
    /// <summary>The int of an <see cref="FrameType.Exit"/> or <see cref="FrameType.Error"/> frame.</summary>
    public int Int => BinaryPrimitives.ReadInt32BigEndian(Payload);
}

public static class FrameCodec
{
    public const int HeaderBytes = 5;

    /// <summary>
    /// The payload sizes <paramref name="from"/> may send in a frame of <paramref name="type"/>, as (least, most); null when that
    /// side never sends that type (so a frame of it is a protocol violation).
    /// </summary>
    public static (int Min, int Max)? Limits(Sender from, FrameType type) => (from, type) switch
    {
        (Sender.Host, FrameType.Hello) => (GuestLimits.SecretBytes, GuestLimits.SecretBytes),
        (Sender.Host, FrameType.Auth) => (GuestLimits.SecretBytes, GuestLimits.SecretBytes),
        (Sender.Host, FrameType.Exec) => (2, GuestLimits.ExecBytes),
        (Sender.Host, FrameType.Stdin) => (1, GuestLimits.StdinBytes),
        (Sender.Host, FrameType.StdinEnd) => (0, 0),
        (Sender.Host, FrameType.TcpConnect) => (2, 2),
        (Sender.Guest, FrameType.Hello) => (GuestHello.Bytes, GuestHello.Bytes),
        (Sender.Guest, FrameType.Stdout) => (1, GuestLimits.OutputBytes),
        (Sender.Guest, FrameType.Stderr) => (1, GuestLimits.OutputBytes),
        (Sender.Guest, FrameType.Exit) => (4, 4),
        (Sender.Guest, FrameType.Error) => (4, 4),
        (Sender.Guest, FrameType.TcpConnected) => (0, 0),
        _ => null,
    };

    /// <summary>
    /// Reads one frame that <paramref name="from"/> sent. Null at a clean end of the stream (before any byte of a frame). The
    /// header is checked against <see cref="Limits"/> before the payload is read, so a peer can never make this allocate more than
    /// the limit of a frame it may send. A violation throws <see cref="GuestProtocolException"/>; an end of the stream inside a
    /// frame throws <see cref="EndOfStreamException"/>.
    /// </summary>
    public static async ValueTask<Frame?> ReadAsync(Stream stream, Sender from, CancellationToken ct)
    {
        var header = new byte[HeaderBytes];
        var got = await stream.ReadAtLeastAsync(header, HeaderBytes, throwOnEndOfStream: false, ct);
        if (got == 0) return null;
        if (got < HeaderBytes) throw new EndOfStreamException("The stream ended inside a frame header.");
        var type = (FrameType)header[0];
        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
        if (Limits(from, type) is not { } limits) throw new GuestProtocolException($"A frame of type {header[0]} is not allowed from the {Name(from)}.");
        if (length < limits.Min || length > limits.Max)
            throw new GuestProtocolException($"A {type} frame of {length} bytes from the {Name(from)} is outside its limit ({limits.Min}-{limits.Max}).");
        var payload = new byte[length];
        if (length > 0) await stream.ReadExactlyAsync(payload, ct);
        return new Frame(type, payload);
    }

    /// <summary>Writes one frame <paramref name="from"/> may send (checked against the same limits), header and payload in one write.</summary>
    public static async ValueTask WriteAsync(Stream stream, Sender from, FrameType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (Limits(from, type) is not { } limits || payload.Length < limits.Min || payload.Length > limits.Max)
            throw new GuestProtocolException($"A {type} frame of {payload.Length} bytes may not be sent by the {Name(from)}.");
        var bytes = new byte[HeaderBytes + payload.Length];
        bytes[0] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(1), (uint)payload.Length);
        payload.Span.CopyTo(bytes.AsSpan(HeaderBytes));
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>The payload of an <see cref="FrameType.Exit"/> or <see cref="FrameType.Error"/> frame.</summary>
    public static byte[] Int(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    /// <summary>The payload of a <see cref="FrameType.TcpConnect"/> frame.</summary>
    public static byte[] Port(ushort port)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, port);
        return bytes;
    }

    /// <summary>Reads the TCP port from a <see cref="FrameType.TcpConnect"/> payload.</summary>
    public static ushort ReadPort(ReadOnlySpan<byte> payload) => BinaryPrimitives.ReadUInt16BigEndian(payload);

    private static string Name(Sender s) => s == Sender.Host ? "host" : "guest";
}

/// <summary>
/// One command for the guest agent: its argv (no shell is added), who it runs as (<c>agent</c> or <c>root</c>), its whole
/// environment (<c>NAME=value</c>; nothing else is inherited) and its working folder.
/// </summary>
public sealed record ExecRequest(IReadOnlyList<string> Argv, string User, IReadOnlyList<string> Env, string Cwd)
{
    public const string AgentUser = "agent";
    public const string RootUser = "root";

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this, GuestJson.Default.ExecRequest);

    /// <summary>A request as received; null when it is not a valid one (<see cref="IsValid"/>).</summary>
    public static ExecRequest? Decode(ReadOnlySpan<byte> payload)
    {
        try
        {
            var request = JsonSerializer.Deserialize(payload, GuestJson.Default.ExecRequest);
            return request is not null && request.IsValid() ? request : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A non-empty argv whose program is an absolute path (nothing is looked up through PATH), a known user,
    /// <c>NAME=value</c> entries with a non-empty name and none of <see cref="IsRefusedName">the names that steer the loader or
    /// a shell before the command runs</see>, an absolute folder, no NUL anywhere and at most
    /// <see cref="GuestLimits.MaxListEntries"/> entries in each list. Both sides check it: the host before it sends, the agent
    /// before it runs anything.
    /// </summary>
    public bool IsValid()
    {
        static bool Clean(string? s) => s is not null && !s.Contains('\0', StringComparison.Ordinal);
        return Argv is { Count: > 0 and <= GuestLimits.MaxListEntries } && Argv.All(Clean) && Argv[0].StartsWith('/')
            && User is AgentUser or RootUser
            && Env is { Count: <= GuestLimits.MaxListEntries }
            && Env.All(e => Clean(e) && e.IndexOf('=', StringComparison.Ordinal) > 0 && !IsRefusedName(e[..e.IndexOf('=', StringComparison.Ordinal)]))
            && Clean(Cwd) && Cwd.StartsWith('/');
    }

    /// <summary>
    /// Variables the heads (the lower's loader, sh, setsid, setpriv) would act on before the command itself runs: the dynamic
    /// loader's (<c>LD_*</c>), glibc's conversion and locale paths (<c>GCONV_PATH</c>, <c>LOCPATH</c>), and the files a shell
    /// sources at start (<c>BASH_ENV</c>, <c>ENV</c>). No command needs them from the host.
    /// </summary>
    public static bool IsRefusedName(string name) =>
        name.StartsWith("LD_", StringComparison.Ordinal) || name is "GCONV_PATH" or "LOCPATH" or "BASH_ENV" or "ENV";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ExecRequest))]
internal sealed partial class GuestJson : JsonSerializerContext;
