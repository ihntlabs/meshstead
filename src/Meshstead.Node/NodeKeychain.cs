using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Meshstead.Node;

public enum NodeKeychainKind
{
    None = 0,
    LinuxSecretTool = 1,
    MacOsKeychain = 2,
    WindowsDpapi = 3,
}

public sealed record KeychainCommandResult(int ExitCode, string Stdout, string Stderr);

/// <summary>Injectable process runner for deterministic testing of OS keychain CLI backends.</summary>
public delegate KeychainCommandResult KeychainCommandRunner(string fileName, IReadOnlyList<string> arguments, string? stdin);

public sealed record KeychainCommandSpec(string FileName, IReadOnlyList<string> Arguments, string? Stdin);

/// <summary>
/// OS-native secret custody for the paired <c>msn_...</c> device token:
/// <list type="bullet">
/// <item>Linux: <c>secret-tool</c> (libsecret / Freedesktop Secret Service, secret piped on stdin)</item>
/// <item>macOS: <c>security</c> Keychain CLI (<c>security -i</c> stdin mode so secret never enters argv)</item>
/// <item>Windows: native Win32 DPAPI (<c>CryptProtectData</c> / <c>CryptUnprotectData</c>, current-user scope, zero NuGet deps)</item>
/// </list>
/// When unavailable (headless Linux, no D-Bus session, or disabled), callers fall back automatically to <c>0600</c> file storage.
/// </summary>
public interface INodeKeychain
{
    NodeKeychainKind Kind { get; }
    string StorageLabel { get; }
    bool TryStore(string account, string secret, out string? inlineProtectedBlob, out string? error);
    bool TryLoad(string account, string? inlineProtectedBlob, out string? secret, out string? error);
    bool TryDelete(string account, out string? error);
}

public sealed class NullNodeKeychain : INodeKeychain
{
    public static readonly NullNodeKeychain Instance = new();

    public NodeKeychainKind Kind => NodeKeychainKind.None;
    public string StorageLabel => "file";

    public bool TryStore(string account, string secret, out string? inlineProtectedBlob, out string? error)
    {
        inlineProtectedBlob = null;
        error = "OS keychain is disabled or unavailable.";
        return false;
    }

    public bool TryLoad(string account, string? inlineProtectedBlob, out string? secret, out string? error)
    {
        secret = null;
        error = "OS keychain is disabled or unavailable.";
        return false;
    }

    public bool TryDelete(string account, out string? error)
    {
        error = null;
        return true;
    }
}

public sealed partial class NodeKeychain : INodeKeychain
{
    public const string ServiceName = "meshstead-node";
    public const string DisableEnvVar = "MESHSTEAD_NODE_DISABLE_KEYCHAIN";
    private const uint CryptProtectUiForbidden = 0x1;

    private readonly NodeKeychainKind _kind;
    private readonly string? _binaryPath;
    private readonly string? _dbusSessionAddress;
    private readonly KeychainCommandRunner _runner;

    internal NodeKeychain(
        NodeKeychainKind kind,
        string? binaryPath,
        KeychainCommandRunner? runner = null,
        string? dbusSessionAddress = null)
    {
        _kind = kind;
        _binaryPath = binaryPath;
        _dbusSessionAddress = dbusSessionAddress;
        _runner = runner ?? ((file, args, stdin) => RunProcess(file, args, stdin, _dbusSessionAddress));
    }

    public NodeKeychainKind Kind => _kind;

    public string StorageLabel => _kind switch
    {
        NodeKeychainKind.LinuxSecretTool => "keychain",
        NodeKeychainKind.MacOsKeychain => "keychain",
        NodeKeychainKind.WindowsDpapi => "dpapi",
        _ => "file",
    };

    public static string AccountForDevice(Guid deviceId) => $"device-{deviceId:N}";

    public static INodeKeychain CreateDefault()
    {
        var disabled = Environment.GetEnvironmentVariable(DisableEnvVar);
        if (string.Equals(disabled, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(disabled, "true", StringComparison.OrdinalIgnoreCase))
        {
            return NullNodeKeychain.Instance;
        }

        var dbusAddress = ResolveDbusSessionAddress(
            Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"),
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"),
            Path.Exists);

        var (kind, bin) = DetectBackend(
            isMac: OperatingSystem.IsMacOS(),
            isWindows: OperatingSystem.IsWindows(),
            isLinux: OperatingSystem.IsLinux(),
            hasDbusSession: dbusAddress is not null,
            commandExists: FindExecutable);

        return kind == NodeKeychainKind.None
            ? NullNodeKeychain.Instance
            : new NodeKeychain(kind, bin, dbusSessionAddress: dbusAddress);
    }

    internal static string? ResolveDbusSessionAddress(
        string? dbusEnv,
        string? xdgRuntimeDir,
        Func<string, bool> pathExists)
    {
        if (!string.IsNullOrWhiteSpace(dbusEnv))
            return dbusEnv.Trim();

        if (!string.IsNullOrWhiteSpace(xdgRuntimeDir))
        {
            var busPath = Path.Combine(xdgRuntimeDir.Trim(), "bus");
            if (pathExists(busPath))
                return $"unix:path={busPath}";
        }

        return null;
    }

    internal static (NodeKeychainKind Kind, string? BinaryPath) DetectBackend(
        bool isMac,
        bool isWindows,
        bool isLinux,
        bool hasDbusSession,
        Func<string, string?> commandExists)
    {
        if (isWindows)
            return (NodeKeychainKind.WindowsDpapi, null);

        if (isMac)
        {
            var security = commandExists("security");
            return security is not null
                ? (NodeKeychainKind.MacOsKeychain, security)
                : (NodeKeychainKind.None, null);
        }

        if (isLinux && hasDbusSession)
        {
            var secretTool = commandExists("secret-tool");
            return secretTool is not null
                ? (NodeKeychainKind.LinuxSecretTool, secretTool)
                : (NodeKeychainKind.None, null);
        }

        return (NodeKeychainKind.None, null);
    }

    internal static KeychainCommandSpec? BuildStoreSpec(NodeKeychainKind kind, string binaryPath, string account, string secret)
    {
        if (!IsSafeIdentifier(account) || !IsSafeSecret(secret))
            return null;

        return kind switch
        {
            NodeKeychainKind.LinuxSecretTool => new KeychainCommandSpec(
                binaryPath,
                ["store", "--label", "Meshstead Node Token", "service", ServiceName, "account", account],
                Stdin: secret),
            // Pass the add-generic-password command over stdin to `security -i` so the token never appears in process argv.
            NodeKeychainKind.MacOsKeychain => new KeychainCommandSpec(
                binaryPath,
                ["-i"],
                Stdin: $"add-generic-password -U -a {account} -s {ServiceName} -w {secret}\n"),
            _ => null,
        };
    }

    internal static KeychainCommandSpec? BuildLoadSpec(NodeKeychainKind kind, string binaryPath, string account)
    {
        if (!IsSafeIdentifier(account))
            return null;

        return kind switch
        {
            NodeKeychainKind.LinuxSecretTool => new KeychainCommandSpec(
                binaryPath,
                ["lookup", "service", ServiceName, "account", account],
                Stdin: null),
            NodeKeychainKind.MacOsKeychain => new KeychainCommandSpec(
                binaryPath,
                ["find-generic-password", "-a", account, "-s", ServiceName, "-w"],
                Stdin: null),
            _ => null,
        };
    }

    internal static KeychainCommandSpec? BuildDeleteSpec(NodeKeychainKind kind, string binaryPath, string account)
    {
        if (!IsSafeIdentifier(account))
            return null;

        return kind switch
        {
            NodeKeychainKind.LinuxSecretTool => new KeychainCommandSpec(
                binaryPath,
                ["clear", "service", ServiceName, "account", account],
                Stdin: null),
            NodeKeychainKind.MacOsKeychain => new KeychainCommandSpec(
                binaryPath,
                ["delete-generic-password", "-a", account, "-s", ServiceName],
                Stdin: null),
            _ => null,
        };
    }

    public bool TryStore(string account, string secret, out string? inlineProtectedBlob, out string? error)
    {
        inlineProtectedBlob = null;
        error = null;

        if (!IsSafeIdentifier(account) || !IsSafeSecret(secret))
        {
            error = "Keychain account or token contains unsupported characters.";
            return false;
        }

        if (_kind == NodeKeychainKind.WindowsDpapi)
            return TryProtectDpapi(account, secret, out inlineProtectedBlob, out error);

        if (_binaryPath is null)
        {
            error = "Keychain binary is not available.";
            return false;
        }

        var spec = BuildStoreSpec(_kind, _binaryPath, account, secret);
        if (spec is null)
        {
            error = "Unsupported keychain backend.";
            return false;
        }

        var result = _runner(spec.FileName, spec.Arguments, spec.Stdin);
        if (result.ExitCode != 0)
        {
            error = string.IsNullOrWhiteSpace(result.Stderr)
                ? $"Keychain store failed with exit code {result.ExitCode}."
                : result.Stderr.Trim();
            return false;
        }

        return true;
    }

    public bool TryLoad(string account, string? inlineProtectedBlob, out string? secret, out string? error)
    {
        secret = null;
        error = null;

        if (!IsSafeIdentifier(account))
        {
            error = "Keychain account identifier is invalid.";
            return false;
        }

        if (_kind == NodeKeychainKind.WindowsDpapi)
            return TryUnprotectDpapi(account, inlineProtectedBlob, out secret, out error);

        if (_binaryPath is null)
        {
            error = "Keychain binary is not available.";
            return false;
        }

        var spec = BuildLoadSpec(_kind, _binaryPath, account);
        if (spec is null)
        {
            error = "Unsupported keychain backend.";
            return false;
        }

        var result = _runner(spec.FileName, spec.Arguments, spec.Stdin);
        if (result.ExitCode != 0)
        {
            error = string.IsNullOrWhiteSpace(result.Stderr)
                ? $"Keychain lookup failed with exit code {result.ExitCode}."
                : result.Stderr.Trim();
            return false;
        }

        var value = result.Stdout.Trim();
        if (string.IsNullOrEmpty(value))
        {
            error = "Keychain returned an empty token.";
            return false;
        }

        secret = value;
        return true;
    }

    public bool TryDelete(string account, out string? error)
    {
        error = null;
        if (!IsSafeIdentifier(account))
            return true;

        if (_kind == NodeKeychainKind.WindowsDpapi || _kind == NodeKeychainKind.None || _binaryPath is null)
            return true;

        var spec = BuildDeleteSpec(_kind, _binaryPath, account);
        if (spec is null)
            return true;

        var result = _runner(spec.FileName, spec.Arguments, spec.Stdin);
        if (result.ExitCode != 0)
        {
            error = string.IsNullOrWhiteSpace(result.Stderr)
                ? $"Keychain delete exited with code {result.ExitCode}."
                : result.Stderr.Trim();
            return false;
        }

        return true;
    }

    internal static bool IsSafeIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128)
            return false;
        foreach (var ch in value)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_' or '.'))
                return false;
        }
        return true;
    }

    internal static bool IsSafeSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024)
            return false;
        foreach (var ch in value)
        {
            // Printable non-whitespace ASCII without quotes/backslashes (covers all base64url msn_... tokens).
            if (ch <= 0x20 || ch >= 0x7F || ch is '"' or '\'' or '\\')
                return false;
        }
        return true;
    }

    private static KeychainCommandResult RunProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string? stdin,
        string? dbusSessionAddress)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);
        Meshstead.NodeProtocol.NodeEnvironmentFilter.StripHardBlocked(psi.Environment);

        // Under systemd --user, DBUS_SESSION_BUS_ADDRESS may be unset even when $XDG_RUNTIME_DIR/bus exists.
        if (!string.IsNullOrWhiteSpace(dbusSessionAddress)
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
        {
            psi.Environment["DBUS_SESSION_BUS_ADDRESS"] = dbusSessionAddress;
        }

        try
        {
            using var process = new Process { StartInfo = psi };
            if (!process.Start())
                return new KeychainCommandResult(-1, "", $"Failed to start '{fileName}'.");

            if (stdin is not null)
                process.StandardInput.Write(stdin);
            process.StandardInput.Close();

            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new KeychainCommandResult(-1, "", $"Keychain command '{fileName}' timed out.");
            }

            return new KeychainCommandResult(process.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            return new KeychainCommandResult(-1, "", ex.Message);
        }
    }

    private static unsafe bool TryProtectDpapi(string account, string secret, out string? base64Blob, out string? error)
    {
        base64Blob = null;
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "Windows DPAPI is only available on Windows.";
            return false;
        }

        var plainBytes = Encoding.UTF8.GetBytes(secret);
        var entropyBytes = Encoding.UTF8.GetBytes($"{ServiceName}:v1:{account}");
        DATA_BLOB outBlob = default;

        try
        {
            fixed (byte* pPlain = plainBytes)
            fixed (byte* pEntropy = entropyBytes)
            {
                var inBlob = new DATA_BLOB { cbData = (uint)plainBytes.Length, pbData = (nint)pPlain };
                var entropyBlob = new DATA_BLOB { cbData = (uint)entropyBytes.Length, pbData = (nint)pEntropy };
                if (!CryptProtectData(ref inBlob, null, ref entropyBlob, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob))
                {
                    error = $"Windows DPAPI CryptProtectData failed (Win32 error {Marshal.GetLastPInvokeError()}).";
                    return false;
                }

                var protectedBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, protectedBytes, 0, protectedBytes.Length);
                base64Blob = Convert.ToBase64String(protectedBytes);
                return true;
            }
        }
        finally
        {
            Array.Clear(plainBytes);
            if (outBlob.pbData != nint.Zero)
                LocalFree(outBlob.pbData);
        }
    }

    private static unsafe bool TryUnprotectDpapi(string account, string? base64Blob, out string? secret, out string? error)
    {
        secret = null;
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "Windows DPAPI is only available on Windows.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(base64Blob))
        {
            error = "Protected DPAPI token blob is missing.";
            return false;
        }

        byte[] cipherBytes;
        try
        {
            cipherBytes = Convert.FromBase64String(base64Blob);
        }
        catch (FormatException)
        {
            error = "Protected DPAPI token blob is not valid Base64.";
            return false;
        }

        var entropyBytes = Encoding.UTF8.GetBytes($"{ServiceName}:v1:{account}");
        DATA_BLOB outBlob = default;

        try
        {
            fixed (byte* pCipher = cipherBytes)
            fixed (byte* pEntropy = entropyBytes)
            {
                var inBlob = new DATA_BLOB { cbData = (uint)cipherBytes.Length, pbData = (nint)pCipher };
                var entropyBlob = new DATA_BLOB { cbData = (uint)entropyBytes.Length, pbData = (nint)pEntropy };
                if (!CryptUnprotectData(ref inBlob, nint.Zero, ref entropyBlob, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob))
                {
                    error = $"Windows DPAPI CryptUnprotectData failed (Win32 error {Marshal.GetLastPInvokeError()}).";
                    return false;
                }

                var plainBytes = new byte[outBlob.cbData];
                try
                {
                    Marshal.Copy(outBlob.pbData, plainBytes, 0, plainBytes.Length);
                    secret = Encoding.UTF8.GetString(plainBytes);
                    return !string.IsNullOrEmpty(secret);
                }
                finally
                {
                    Array.Clear(plainBytes);
                }
            }
        }
        finally
        {
            if (outBlob.pbData != nint.Zero)
                LocalFree(outBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public uint cbData;
        public nint pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        nint ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint LocalFree(nint hMem);

    private static string? FindExecutable(string name)
    {
        if (Path.IsPathFullyQualified(name))
            return File.Exists(name) ? name : null;

        if (!OperatingSystem.IsWindows())
        {
            foreach (var common in new[] { "/usr/bin/" + name, "/bin/" + name, "/usr/local/bin/" + name })
            {
                if (File.Exists(common)) return common;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), name);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }
        return null;
    }
}
