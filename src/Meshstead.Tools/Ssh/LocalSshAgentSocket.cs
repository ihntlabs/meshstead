using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Secrets;

namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Ephemeral zero-disk OpenSSH authentication agent (<c>draft-miller-ssh-agent</c>) backed solely by an
/// in-memory <see cref="SshSignerKey"/>. Creates a <c>0700</c> directory under <c>/tmp/ms-ssh-&lt;guid&gt;</c>
/// containing ONLY:
/// <list type="number">
/// <item><c>known_hosts</c> (<c>0600</c>): pinned host key aliased to <see cref="HostKeyAlias"/>.</item>
/// <item><c>id.pub</c> (<c>0600</c>): public key line required by <c>-o IdentitiesOnly=yes</c>.</item>
/// <item><c>agent.sock</c> (<c>0600</c>): Unix domain socket serving opcodes <c>11</c> and <c>13</c>.</item>
/// </list>
/// Zero private-key bytes ever touch disk. On <see cref="DisposeAsync"/>, the socket closes, the signer
/// zeroes key material in RAM, and the directory is deleted.
/// </summary>
public sealed class LocalSshAgentSocket : IAsyncDisposable
{
    public const string HostKeyAlias = SshWorkspaceTarget.DefaultKeyAlias;
    public const int MaxMessageBytes = 256 * 1024;

    private const byte SshAgentFailure = 5;
    private const byte SshAgentRequestIdentities = 11;
    private const byte SshAgentIdentitiesAnswer = 12;
    private const byte SshAgentSignRequest = 13;
    private const byte SshAgentSignResponse = 14;

    private readonly SshSignerKey _signer;
    private readonly Socket _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _disposed;

    private LocalSshAgentSocket(
        string directoryPath,
        string knownHostsPath,
        string publicKeyPath,
        string socketPath,
        SshSignerKey signer,
        Socket listener)
    {
        DirectoryPath = directoryPath;
        KnownHostsPath = knownHostsPath;
        PublicKeyPath = publicKeyPath;
        SocketPath = socketPath;
        _signer = signer;
        _listener = listener;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string DirectoryPath { get; }
    public string KnownHostsPath { get; }
    public string PublicKeyPath { get; }
    public string SocketPath { get; }

    /// <summary>
    /// Creates an ephemeral agent directory and starts serving <paramref name="signer"/> over <c>agent.sock</c>.
    /// Takes ownership of <paramref name="signer"/> and disposes it when the socket is disposed.
    /// </summary>
    public static Task<LocalSshAgentSocket> CreateAsync(
        SshSignerKey signer,
        string pinnedHostKeyType,
        string pinnedHostKeyBase64,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(signer);
        ct.ThrowIfCancellationRequested();

        if (!SshWorkspaceTarget.TryValidateHostKey(pinnedHostKeyType, pinnedHostKeyBase64, out _, out var keyError))
            throw new ArgumentException(keyError ?? "Invalid pinned host key.", nameof(pinnedHostKeyBase64));

        var baseTmp = Directory.Exists("/tmp") ? "/tmp" : Path.GetTempPath();
        var dir = Path.Combine(baseTmp, $"ms-ssh-{Guid.NewGuid():N}");
        var knownHostsPath = Path.Combine(dir, "known_hosts");
        var publicKeyPath = Path.Combine(dir, "id.pub");
        var socketPath = Path.Combine(dir, "agent.sock");

        Socket? listener = null;
        try
        {
            CreatePrivateDirectory(dir);

            WritePrivateFile(knownHostsPath, $"{HostKeyAlias} {pinnedHostKeyType} {pinnedHostKeyBase64}\n");
            WritePrivateFile(publicKeyPath, $"{signer.PublicKeyLine.Trim()}\n");

            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            SetMode0600(socketPath);
            listener.Listen(8);

            return Task.FromResult(new LocalSshAgentSocket(dir, knownHostsPath, publicKeyPath, socketPath, signer, listener));
        }
        catch
        {
            try { listener?.Dispose(); } catch { }
            signer.Dispose();
            TryDeleteDirectory(dir);
            throw;
        }
    }

    /// <summary>
    /// Builds a hardened <see cref="ProcessStartInfo"/> for <c>ssh</c> using a minimal cleared environment,
    /// strict host-key pinning, zero forwarding (unless <paramref name="allowPortForward"/> is set for <c>-W</c>),
    /// and direct dialing of <paramref name="checkedIp"/> with <c>--</c>.
    /// </summary>
    public ProcessStartInfo CreateSshStartInfo(
        int port,
        string username,
        IPAddress checkedIp,
        string? remoteCommand = null,
        int? forwardLocalPort = null)
    {
        ArgumentNullException.ThrowIfNull(checkedIp);
        if (!SshWorkspaceTarget.IsValidPort(port))
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");
        if (!SshWorkspaceTarget.IsValidUsername(username))
            throw new ArgumentException("Invalid SSH username.", nameof(username));

        var psi = new ProcessStartInfo
        {
            FileName = ResolveBinary("ssh", "/usr/bin/ssh"),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        psi.Environment.Clear();
        psi.Environment["PATH"] = "/usr/bin:/bin";
        psi.Environment["HOME"] = "/nonexistent";
        psi.Environment["LC_ALL"] = "C.UTF-8";
        psi.Environment["SSH_AUTH_SOCK"] = SocketPath;

        var args = psi.ArgumentList;
        args.Add("-F");
        args.Add("/dev/null");
        args.Add("-o");
        args.Add("BatchMode=yes");
        args.Add("-o");
        args.Add("StrictHostKeyChecking=yes");
        args.Add("-o");
        args.Add($"UserKnownHostsFile={KnownHostsPath}");
        args.Add("-o");
        args.Add("GlobalKnownHostsFile=/dev/null");
        args.Add("-o");
        args.Add($"HostKeyAlias={HostKeyAlias}");
        args.Add("-o");
        args.Add("IdentitiesOnly=yes");
        args.Add("-o");
        args.Add($"IdentityFile={PublicKeyPath}");
        args.Add("-o");
        args.Add("ForwardAgent=no");
        args.Add("-o");
        args.Add("ForwardX11=no");
        args.Add("-o");
        args.Add("PermitLocalCommand=no");
        args.Add("-o");
        args.Add(forwardLocalPort is null ? "ClearAllForwardings=yes" : "ExitOnForwardFailure=yes");
        args.Add("-o");
        args.Add("KbdInteractiveAuthentication=no");
        args.Add("-o");
        args.Add("PasswordAuthentication=no");
        args.Add("-o");
        args.Add("ConnectTimeout=10");
        args.Add("-o");
        args.Add("ServerAliveInterval=15");
        args.Add("-o");
        args.Add("ServerAliveCountMax=2");
        args.Add("-o");
        args.Add("LogLevel=ERROR");
        args.Add("-T");

        if (forwardLocalPort is { } fwdPort)
        {
            args.Add("-W");
            args.Add($"127.0.0.1:{fwdPort}");
        }

        args.Add("-p");
        args.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        args.Add("-l");
        args.Add(username);
        args.Add("--");
        args.Add(checkedIp.ToString());

        if (forwardLocalPort is null && remoteCommand is not null)
            args.Add(remoteCommand);

        return psi;
    }

    public static ProcessStartInfo CreateCleanToolStartInfo(string binaryName, string preferredAbsolutePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ResolveBinary(binaryName, preferredAbsolutePath),
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment.Clear();
        psi.Environment["PATH"] = "/usr/bin:/bin";
        psi.Environment["HOME"] = "/nonexistent";
        psi.Environment["LC_ALL"] = "C.UTF-8";
        return psi;
    }

    public static string ResolveBinary(string binaryName, string preferredAbsolutePath) =>
        File.Exists(preferredAbsolutePath) ? preferredAbsolutePath : binaryName;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { await _cts.CancelAsync(); } catch { }
        try { _listener.Dispose(); } catch { }
        try
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown timeouts/cancellations.
        }
        _signer.Dispose();
        _cts.Dispose();
        TryDeleteDirectory(DirectoryPath);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(() => ServeClientAsync(client, _cts.Token));
        }
    }

    private async Task ServeClientAsync(Socket client, CancellationToken ct)
    {
        await using var stream = new NetworkStream(client, ownsSocket: true);
        var header = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactOrEofAsync(stream, header, ct))
                    return;

                var length = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (length == 0 || length > MaxMessageBytes)
                    return;

                var payload = new byte[length];
                if (!await ReadExactOrEofAsync(stream, payload, ct))
                    return;

                var response = HandleMessage(payload);
                await WriteFrameAsync(stream, response, ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // Client disconnected or agent disposed.
        }
    }

    private byte[] HandleMessage(ReadOnlySpan<byte> payload)
    {
        var opcode = payload[0];
        var body = payload[1..];

        switch (opcode)
        {
            case SshAgentRequestIdentities:
            {
                using var ms = new MemoryStream();
                ms.WriteByte(SshAgentIdentitiesAnswer);
                Span<byte> countBuf = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(countBuf, 1);
                ms.Write(countBuf);
                SshKeyGen.WriteSshString(ms, _signer.PublicKeyBlob);
                SshKeyGen.WriteSshString(ms, Encoding.UTF8.GetBytes(_signer.Comment));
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

                if (!keyBlob.AsSpan().SequenceEqual(_signer.PublicKeyBlob))
                    return [SshAgentFailure];

                var flags = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(offset, 4));
                var sigBlob = _signer.Sign(data, flags);
                if (sigBlob is null)
                    return [SshAgentFailure];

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
                return false;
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

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            Directory.CreateDirectory(path);
        }
    }

    private static void WritePrivateFile(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            using var fs = new FileStream(path, options);
            fs.Write(bytes);
            fs.Flush();
        }
        else
        {
            File.WriteAllBytes(path, bytes);
        }
    }

    private static void SetMode0600(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of ephemeral temp dir.
        }
    }
}
