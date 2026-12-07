using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;

namespace Meshstead.Tools;

/// <summary>
/// Out-of-VM OpenSSH <c>ssh-agent</c> wire protocol broker (<c>draft-miller-ssh-agent</c>) served over an admitted
/// egress tunnel targeting <c>ssh-agent-&lt;leaseId&gt;.meshstead.internal:22</c>. Never dials the network and never
/// logs key blobs, signatures, or payload bytes.
/// </summary>
public sealed class SshAgentBroker(TimeProvider? time = null)
{
    public const int VirtualPort = 22;
    public const string HostPrefix = "ssh-agent-";
    public const string HostSuffix = ".meshstead.internal";
    public const int MaxMessageBytes = 256 * 1024;

    private const byte SshAgentFailure = 5;
    private const byte SshAgentRequestIdentities = 11;
    private const byte SshAgentIdentitiesAnswer = 12;
    private const byte SshAgentSignRequest = 13;
    private const byte SshAgentSignResponse = 14;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public static string HostFor(Guid leaseId) => $"{HostPrefix}{leaseId:N}{HostSuffix}";

    public static bool TryParseLeaseHost(string? host, out Guid leaseId)
    {
        leaseId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(host)) return false;
        var trimmed = host.Trim();
        if (!trimmed.StartsWith(HostPrefix, StringComparison.OrdinalIgnoreCase)
            || !trimmed.EndsWith(HostSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var hex = trimmed.AsSpan(HostPrefix.Length, trimmed.Length - HostPrefix.Length - HostSuffix.Length);
        return hex.Length == 32 && Guid.TryParseExact(hex, "N", out leaseId);
    }

    public async Task ServeAsync(Stream client, EgressConnection connection, TimeSpan idleTimeout, CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(connection);

        var header = new byte[4];
        try
        {
            while (!stopping.IsCancellationRequested && !connection.Cut.IsCancellationRequested)
            {
                using var idleCts = new CancellationTokenSource(idleTimeout, _time);
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(stopping, connection.Cut, idleCts.Token);

                var readHeader = await ReadExactOrEofAsync(client, header, readCts.Token);
                if (!readHeader)
                {
                    connection.Ended(EgressEnd.Closed);
                    return;
                }

                var length = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (length == 0 || length > MaxMessageBytes)
                {
                    connection.Ended(EgressEnd.Closed);
                    return;
                }

                var payload = new byte[length];
                if (!await ReadExactOrEofAsync(client, payload, readCts.Token))
                {
                    connection.Ended(EgressEnd.Closed);
                    return;
                }

                var response = HandleMessage(connection, payload);
                await WriteFrameAsync(client, response, readCts.Token);
            }
        }
        catch (OperationCanceledException) when (connection.Cut.IsCancellationRequested)
        {
            // Connection cut by command end / org off.
        }
        catch (OperationCanceledException)
        {
            connection.Ended(EgressEnd.Idle);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            connection.Ended(EgressEnd.Closed);
        }
    }

    private static byte[] HandleMessage(EgressConnection connection, ReadOnlySpan<byte> payload)
    {
        var opcode = payload[0];
        var body = payload[1..];

        switch (opcode)
        {
            case SshAgentRequestIdentities:
            {
                var identities = connection.ListSshIdentities();
                if (identities is null) return [SshAgentFailure];

                using var ms = new MemoryStream();
                ms.WriteByte(SshAgentIdentitiesAnswer);
                Span<byte> countBuf = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(countBuf, (uint)identities.Count);
                ms.Write(countBuf);
                foreach (var (pubBlob, comment) in identities)
                {
                    SshKeyGen.WriteSshString(ms, pubBlob);
                    SshKeyGen.WriteSshString(ms, Encoding.UTF8.GetBytes(comment));
                }
                return ms.ToArray();
            }

            case SshAgentSignRequest:
            {
                var offset = 0;
                if (!SshKeyGen.TryReadSshString(body, ref offset, out var keyBlob)
                    || !SshKeyGen.TryReadSshString(body, ref offset, out var data)
                    || offset + 4 > body.Length)
                {
                    return [SshAgentFailure];
                }
                var flags = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(offset, 4));
                var sigBlob = connection.SignSsh(keyBlob, data, flags);
                if (sigBlob is null) return [SshAgentFailure];

                using var ms = new MemoryStream();
                ms.WriteByte(SshAgentSignResponse);
                SshKeyGen.WriteSshString(ms, sigBlob);
                return ms.ToArray();
            }

            default:
                return [SshAgentFailure];
        }
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (n == 0)
            {
                if (offset == 0) return false;
                return false;
            }
            offset += n;
        }
        return true;
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
    }
}
