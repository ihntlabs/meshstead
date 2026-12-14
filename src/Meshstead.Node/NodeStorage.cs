using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

public sealed record NodeCredentials(
    string ServerUrl,
    string HubPath,
    Guid DeviceId,
    string DeviceName,
    string Token,
    string TokenPrefix,
    DateTimeOffset PairedAt,
    string? TokenStorage = null,
    string? KeychainAccount = null,
    string? ProtectedToken = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(NodeCredentials))]
internal sealed partial class NodeLocalJsonContext : JsonSerializerContext;

/// <summary>
/// Manages <c>~/.config/meshstead-node</c> (<c>0700</c>), <c>credentials.json</c> (<c>0600</c>),
/// optional OS keychain token custody (<see cref="INodeKeychain"/> with automatic <c>0600</c> file fallback),
/// and <c>policy.json</c> (<c>0600</c>), failing closed if permissions are broader than owner-only on Unix.
/// </summary>
public sealed class NodeStorage
{
    private readonly INodeKeychain _keychain;

    public string ConfigDir { get; }
    public string HomeDir { get; }
    public string CredentialsPath => Path.Combine(ConfigDir, "credentials.json");
    public string PolicyPath => Path.Combine(ConfigDir, "policy.json");
    public string ControlSocketPath => Path.Combine(ConfigDir, "control.sock");
    public INodeKeychain Keychain => _keychain;
    public string LastTokenStorage { get; private set; } = "file";

    public NodeStorage(string? configDir = null, string? homeDir = null, INodeKeychain? keychain = null)
    {
        HomeDir = string.IsNullOrWhiteSpace(homeDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDir;

        if (!string.IsNullOrWhiteSpace(configDir))
        {
            ConfigDir = Path.GetFullPath(configDir);
            // Explicit configDir (typically tests) uses NullNodeKeychain unless a keychain is injected explicitly.
            _keychain = keychain ?? NullNodeKeychain.Instance;
        }
        else if (Environment.GetEnvironmentVariable("MESHSTEAD_NODE_HOME") is { Length: > 0 } envDir)
        {
            ConfigDir = Path.GetFullPath(envDir);
            _keychain = keychain ?? NodeKeychain.CreateDefault();
        }
        else if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            ConfigDir = Path.Combine(appData, "meshstead-node");
            _keychain = keychain ?? NodeKeychain.CreateDefault();
        }
        else
        {
            ConfigDir = Path.Combine(HomeDir, ".config", "meshstead-node");
            _keychain = keychain ?? NodeKeychain.CreateDefault();
        }
    }

    public void EnsureConfigDir()
    {
        if (!Directory.Exists(ConfigDir))
        {
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(ConfigDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            else
            {
                Directory.CreateDirectory(ConfigDir);
            }
        }
        else if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(ConfigDir);
            if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                         | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            {
                throw new UnauthorizedAccessException(
                    $"Config directory '{ConfigDir}' has overly broad permissions; run `chmod 700 \"{ConfigDir}\"` first.");
            }
        }
    }

    public void SaveCredentials(NodeCredentials credentials)
    {
        EnsureConfigDir();
        NodeCredentials toPersist;

        if (_keychain.Kind != NodeKeychainKind.None)
        {
            var account = string.IsNullOrWhiteSpace(credentials.KeychainAccount)
                ? NodeKeychain.AccountForDevice(credentials.DeviceId)
                : credentials.KeychainAccount;

            if (_keychain.TryStore(account, credentials.Token, out var protectedBlob, out _))
            {
                var label = _keychain.StorageLabel;
                LastTokenStorage = label;
                toPersist = credentials with
                {
                    Token = "",
                    TokenStorage = label,
                    KeychainAccount = account,
                    ProtectedToken = protectedBlob,
                };
            }
            else
            {
                LastTokenStorage = "file";
                toPersist = credentials with
                {
                    TokenStorage = "file",
                    KeychainAccount = null,
                    ProtectedToken = null,
                };
            }
        }
        else
        {
            LastTokenStorage = "file";
            toPersist = credentials with
            {
                TokenStorage = "file",
                KeychainAccount = null,
                ProtectedToken = null,
            };
        }

        var json = JsonSerializer.Serialize(toPersist, NodeLocalJsonContext.Default.NodeCredentials);
        WriteOwnerOnlyFile(CredentialsPath, json);
    }

    public NodeCredentials? LoadCredentials(out string? error)
    {
        error = null;
        if (!File.Exists(CredentialsPath))
            return null;

        if (NodePolicy.CheckConfigPermissions(CredentialsPath, ConfigDir) is { } permError)
        {
            error = permError;
            return null;
        }

        try
        {
            var json = File.ReadAllText(CredentialsPath, Encoding.UTF8);
            var creds = JsonSerializer.Deserialize(json, NodeLocalJsonContext.Default.NodeCredentials);
            if (creds is null || string.IsNullOrWhiteSpace(creds.ServerUrl))
            {
                error = "Credentials file is incomplete or corrupted.";
                return null;
            }

            var storageMode = string.IsNullOrWhiteSpace(creds.TokenStorage) ? "file" : creds.TokenStorage.Trim().ToLowerInvariant();
            if (storageMode is "keychain" or "dpapi")
            {
                var account = string.IsNullOrWhiteSpace(creds.KeychainAccount)
                    ? NodeKeychain.AccountForDevice(creds.DeviceId)
                    : creds.KeychainAccount;

                if (!_keychain.TryLoad(account, creds.ProtectedToken, out var loadedToken, out var kcErr)
                    || string.IsNullOrWhiteSpace(loadedToken))
                {
                    error = $"Could not load device token from OS {storageMode}: {kcErr ?? "token not found"}. Re-pair this device or unlock your OS keychain.";
                    return null;
                }

                LastTokenStorage = storageMode;
                return creds with { Token = loadedToken, TokenStorage = storageMode, KeychainAccount = account };
            }

            if (string.IsNullOrWhiteSpace(creds.Token))
            {
                error = "Credentials file is incomplete or corrupted.";
                return null;
            }

            LastTokenStorage = "file";
            return creds with { TokenStorage = "file" };
        }
        catch (Exception ex)
        {
            error = $"Could not read credentials: {ex.Message}";
            return null;
        }
    }

    /// <summary>Deletes stored credentials from both the OS keychain (if used) and <c>credentials.json</c>.</summary>
    public bool DeleteCredentials(out string? error)
    {
        error = null;
        string? accountToDelete = null;
        var shouldClearKeychain = false;

        if (File.Exists(CredentialsPath))
        {
            try
            {
                var json = File.ReadAllText(CredentialsPath, Encoding.UTF8);
                var creds = JsonSerializer.Deserialize(json, NodeLocalJsonContext.Default.NodeCredentials);
                if (creds is not null && string.Equals(creds.TokenStorage, "keychain", StringComparison.OrdinalIgnoreCase))
                {
                    shouldClearKeychain = true;
                    accountToDelete = string.IsNullOrWhiteSpace(creds.KeychainAccount)
                        ? NodeKeychain.AccountForDevice(creds.DeviceId)
                        : creds.KeychainAccount;
                }
            }
            catch
            {
                // Still proceed to remove local credentials.json.
            }

            try
            {
                File.Delete(CredentialsPath);
            }
            catch (Exception ex)
            {
                error = $"Could not delete '{CredentialsPath}': {ex.Message}";
                return false;
            }
        }

        if (shouldClearKeychain && accountToDelete is not null)
            _keychain.TryDelete(accountToDelete, out _);

        return true;
    }

    public NodePolicyConfig LoadPolicyConfig(out string? error)
    {
        error = null;
        if (!File.Exists(PolicyPath))
            return new NodePolicyConfig();

        if (NodePolicy.CheckConfigPermissions(PolicyPath, ConfigDir) is { } permError)
        {
            error = permError;
            return new NodePolicyConfig { Files = NodeFilesPosture.Off, Shell = NodeShellPosture.Off, Screen = NodeScreenPosture.Off, Cua = NodeCuaPosture.Off };
        }

        try
        {
            var json = File.ReadAllText(PolicyPath, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, NodeProtocolJsonContext.Indented.NodePolicyConfig)
                ?? new NodePolicyConfig { Files = NodeFilesPosture.Off, Shell = NodeShellPosture.Off, Screen = NodeScreenPosture.Off, Cua = NodeCuaPosture.Off };
        }
        catch (Exception ex)
        {
            error = $"Could not parse policy.json (failing closed to Off): {ex.Message}";
            return new NodePolicyConfig { Files = NodeFilesPosture.Off, Shell = NodeShellPosture.Off, Screen = NodeScreenPosture.Off, Cua = NodeCuaPosture.Off };
        }
    }

    public NodePolicy LoadImmutablePolicy(out string? warning)
    {
        var cfg = LoadPolicyConfig(out warning);
        if (warning is not null)
            return NodePolicy.FailClosed(HomeDir, ConfigDir);
        return NodePolicy.Create(cfg, HomeDir, ConfigDir);
    }

    public void SavePolicyConfig(NodePolicyConfig config)
    {
        EnsureConfigDir();
        var json = JsonSerializer.Serialize(config, NodeProtocolJsonContext.Indented.NodePolicyConfig);
        WriteOwnerOnlyFile(PolicyPath, json);
    }

    private static void WriteOwnerOnlyFile(string path, string content)
    {
        var tempPath = path + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            if (!OperatingSystem.IsWindows())
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                };
                using (var fs = new FileStream(tempPath, options))
                    fs.Write(bytes);
                File.Move(tempPath, path, overwrite: true);
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            else
            {
                File.WriteAllBytes(tempPath, bytes);
                File.Move(tempPath, path, overwrite: true);
            }
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }
}
