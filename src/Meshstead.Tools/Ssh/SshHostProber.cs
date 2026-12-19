using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using Meshstead.Secrets;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.WorkspaceBindings;

/// <summary>
/// Enforces Wall-2 SSRF / DNS-rebinding guards before every <c>ssh-keyscan</c> and <c>ssh</c> dial,
/// performs zero-credential TOFU host-key probing, and tests key authentication + remote <c>RootPath</c>.
/// </summary>
public sealed class SshHostProber : ISshHostProber
{
    public const int ProbeTimeoutSeconds = 8;
    public const int TestConnectionTimeoutSeconds = 15;

    private static readonly string[] PreferredKeyOrder =
    [
        "ssh-ed25519",
        "ecdsa-sha2-nistp256",
        "ecdsa-sha2-nistp384",
        "ecdsa-sha2-nistp521",
        "ssh-rsa",
    ];

    private readonly IHostResolver _resolver;
    private readonly GuardFloor _floor;
    private readonly Func<Guid, string, int, CancellationToken, Task<InternalDestination?>> _internalDestinationLookup;
    private readonly TimeProvider _time;
    private readonly bool _allowLoopbackForTests;

    public SshHostProber(
        IHostResolver resolver,
        GuardFloor floor,
        Func<Guid, string, int, CancellationToken, Task<InternalDestination?>> internalDestinationLookup,
        TimeProvider? time = null,
        bool allowLoopbackForTests = false)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _floor = floor ?? throw new ArgumentNullException(nameof(floor));
        _internalDestinationLookup = internalDestinationLookup ?? throw new ArgumentNullException(nameof(internalDestinationLookup));
        _time = time ?? TimeProvider.System;
        _allowLoopbackForTests = allowLoopbackForTests;
    }

    public SshHostProber(
        IHostResolver resolver,
        GuardFloor floor,
        IServiceScopeFactory scopes,
        TimeProvider? time = null)
        : this(
            resolver,
            floor,
            async (orgId, host, port, ct) =>
            {
                await using var scope = scopes.CreateAsyncScope();
                var destinations = scope.ServiceProvider.GetService<InternalDestinations>();
                if (destinations is null) return null;
                return await destinations.FindAsync(new OrgId(orgId), host, port, ct);
            },
            time,
            allowLoopbackForTests: false)
    {
    }

    public async Task<ResolvedSshAddress> ResolveAndCheckAsync(
        Guid orgId,
        string host,
        int port,
        bool isPersonal,
        bool allowSelfHost,
        IReadOnlyList<string>? pinnedAddresses,
        CancellationToken ct)
    {
        if (!SshWorkspaceTarget.TryNormalizeHost(host, out var normHost, out var hostError))
            throw new FetchRefusedException(hostError ?? "Invalid SSH host.", FetchRefusal.Local);

        if (GuardedConnector.NormaliseHost(normHost) is not { } guardedHost || !SshWorkspaceTarget.IsValidHost(guardedHost))
            throw new FetchRefusedException($"Host {host} is not valid.", FetchRefusal.Local);

        if (!SshWorkspaceTarget.IsValidPort(port))
            throw new FetchRefusedException($"Port {port} is not valid.", FetchRefusal.Local);

        IPAddress[] raw = IPAddress.TryParse(guardedHost, out var literal)
            ? [literal]
            : await _resolver.ResolveAsync(guardedHost, ct);

        if (raw.Length == 0)
            throw new FetchRefusedException($"{guardedHost} has no address, so SSH cannot connect to it.", FetchRefusal.NoAddress);

        var addresses = raw.Select(Reach.Standard).Distinct().ToList();
        var effectiveAllowSelfHost = !isPersonal && allowSelfHost;

        foreach (var ip in addresses)
        {
            if (_allowLoopbackForTests && IPAddress.IsLoopback(ip))
                continue;

            if (_floor.Refuses(ip, effectiveAllowSelfHost))
            {
                throw new FetchRefusedException(
                    $"Meshstead can't reach {guardedHost}:{port}: it is this server's own address, loopback, metadata, or a blocked subnet.",
                    FetchRefusal.Local,
                    floor: true);
            }
        }

        var allPublic = addresses.All(UrlGuard.IsPublic);
        var allNonPublic = addresses.All(a => !UrlGuard.IsPublic(a));

        if (!allPublic && !allNonPublic)
        {
            throw new FetchRefusedException(
                $"{guardedHost} resolves to both public and private addresses, so SSH won't connect to it.",
                FetchRefusal.Local);
        }

        var allStrings = addresses.Select(a => a.ToString()).ToList();

        if (isPersonal)
        {
            if (allNonPublic)
            {
                var loopbackAllowedForTest = _allowLoopbackForTests && addresses.All(IPAddress.IsLoopback);
                if (!loopbackAllowedForTest)
                {
                    var approved = await _internalDestinationLookup(orgId, guardedHost, port, ct);
                    if (approved is null || approved.Addresses.Count == 0)
                    {
                        throw new FetchRefusedException(
                            $"{guardedHost}:{port} is on a private network and has not been approved by an administrator.",
                            FetchRefusal.Local);
                    }

                    var approvedSet = approved.Addresses
                        .Select(a => IPAddress.TryParse(a, out var ip) ? Reach.Standard(ip).ToString() : null)
                        .OfType<string>()
                        .ToHashSet(StringComparer.Ordinal);

                    if (allStrings.Any(s => !approvedSet.Contains(s)))
                    {
                        throw new FetchRefusedException(
                            $"{guardedHost}:{port} resolved to an address that does not match its admin-approved destination.",
                            FetchRefusal.Local);
                    }
                }
            }
        }
        else if (allNonPublic || (effectiveAllowSelfHost && addresses.Any(_floor.IsHostAddress)))
        {
            if (pinnedAddresses is not null)
            {
                if (pinnedAddresses.Count == 0)
                {
                    throw new FetchRefusedException(
                        $"{guardedHost}:{port} is missing pinned addresses and cannot be dialed.",
                        FetchRefusal.Local);
                }

                var pinnedSet = pinnedAddresses
                    .Select(a => IPAddress.TryParse(a, out var ip) ? Reach.Standard(ip).ToString() : a.Trim())
                    .ToHashSet(StringComparer.Ordinal);

                if (allStrings.Any(s => !pinnedSet.Contains(s)))
                {
                    throw new FetchRefusedException(
                        $"{guardedHost}:{port} resolved to a different address than when it was pinned.",
                        FetchRefusal.Local);
                }
            }
        }

        return new ResolvedSshAddress(guardedHost, port, addresses[0], IsInternalHost: allNonPublic, allStrings);
    }

    public async Task<SshHostProbeResult> ProbeAsync(
        Guid orgId,
        string host,
        int port,
        bool isPersonal,
        bool allowSelfHost,
        CancellationToken ct)
    {
        var resolved = await ResolveAndCheckAsync(
            orgId,
            host,
            port,
            isPersonal,
            allowSelfHost,
            pinnedAddresses: null,
            ct);

        var psi = LocalSshAgentSocket.CreateCleanToolStartInfo("ssh-keyscan", "/usr/bin/ssh-keyscan");
        psi.ArgumentList.Add("-T");
        psi.ArgumentList.Add("5");
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add("ed25519,ecdsa,rsa");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(resolved.Port.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(resolved.DialAddress.ToString());

        using var process = Process.Start(psi)
            ?? throw new SandboxUnavailableException("Could not start ssh-keyscan.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(ProbeTimeoutSeconds));

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (ct.IsCancellationRequested)
                throw;
            throw new SandboxUnavailableException($"Timed out probing SSH host {resolved.NormalizedHost}:{resolved.Port}.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (!TryPickBestHostKey(stdout, out var keyType, out var keyBase64, out var fingerprint))
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? "No supported SSH host key was returned." : stderr.Trim();
            throw new SandboxUnavailableException($"Could not probe SSH host key for {resolved.NormalizedHost}:{resolved.Port}. {detail}");
        }

        return new SshHostProbeResult(
            resolved.NormalizedHost,
            resolved.Port,
            keyType,
            keyBase64,
            fingerprint,
            resolved.IsInternalHost,
            resolved.AllAddresses);
    }

    public async Task<SshConnectionTestResult> TestConnectionAsync(
        SshWorkspaceTarget target,
        string privateKeyPem,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (!SshWorkspaceTarget.TryNormalizeRootPath(target.RootPath, out var rootPath, out var rootErr))
            return new SshConnectionTestResult(false, rootErr ?? "Invalid root path.", null);

        if (!SshSignerKey.TryParse(privateKeyPem, "meshstead", out var signer) || signer is null)
            return new SshConnectionTestResult(false, "Saved SSH private key could not be parsed.", null);

        ResolvedSshAddress resolved;
        try
        {
            resolved = await ResolveAndCheckAsync(
                target.OrgId,
                target.Host,
                target.Port,
                target.IsPersonal,
                target.AllowSelfHost,
                target.PinnedAddresses,
                ct);
        }
        catch (FetchRefusedException ex)
        {
            signer.Dispose();
            return new SshConnectionTestResult(false, ex.Message, null);
        }

        await using var agent = await LocalSshAgentSocket.CreateAsync(
            signer,
            target.PinnedHostKeyType,
            target.PinnedHostKeyBase64,
            ct);

        var cmd = $"true && test -d {SshRemoteScripts.QuoteSh(rootPath)}";
        var psi = agent.CreateSshStartInfo(resolved.Port, target.Username, resolved.DialAddress, remoteCommand: cmd);

        using var process = Process.Start(psi);
        if (process is null)
            return new SshConnectionTestResult(false, "Could not start ssh client.", null);

        process.StandardInput.Close();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TestConnectionTimeoutSeconds));

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (ct.IsCancellationRequested)
                throw;
            return new SshConnectionTestResult(false, "SSH connection test timed out.", null);
        }

        _ = await stdoutTask;
        var stderr = (await stderrTask).Trim();

        if (process.ExitCode == 0)
            return new SshConnectionTestResult(true, $"Connected and verified {rootPath}.", _time.GetUtcNow());

        var msg = string.IsNullOrEmpty(stderr)
            ? $"SSH connection test failed with exit code {process.ExitCode}. Confirm authorized_keys and that {rootPath} exists."
            : $"SSH connection test failed: {stderr}";
        return new SshConnectionTestResult(false, msg, null);
    }

    internal static bool TryPickBestHostKey(
        string keyscanOutput,
        out string keyType,
        out string keyBase64,
        out string fingerprint)
    {
        keyType = "";
        keyBase64 = "";
        fingerprint = "";

        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in keyscanOutput.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
                continue;

            var candidateType = parts[1];
            var candidateKey = parts[2];
            if (SshWorkspaceTarget.IsAllowedHostKeyType(candidateType)
                && SshWorkspaceTarget.TryValidateHostKey(candidateType, candidateKey, out _, out _))
            {
                found.TryAdd(candidateType, candidateKey);
            }
        }

        foreach (var preferred in PreferredKeyOrder)
        {
            if (found.TryGetValue(preferred, out var key)
                && SshWorkspaceTarget.TryValidateHostKey(preferred, key, out var fp, out _))
            {
                keyType = preferred;
                keyBase64 = key;
                fingerprint = fp;
                return true;
            }
        }

        return false;
    }

    internal static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process already exited.
        }
    }
}
