using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.WorkspaceBindings;

namespace Meshstead.Core.Tests.Ssh;

/// <summary>
/// End-to-end integration tests running against a real unprivileged localhost <c>/usr/sbin/sshd</c> instance.
/// Skips gracefully only when <c>/usr/sbin/sshd</c> or <c>ssh-keyscan</c> is unavailable on the host.
/// </summary>
public sealed class SshIntegrationTests
{
    private const string SshdPath = "/usr/sbin/sshd";

    private sealed class LoopbackResolver : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
    }

    private sealed class EphemeralSshd : IAsyncDisposable
    {
        private readonly Process _sshd;
        public string TempDir { get; }
        public string RootPath { get; }
        public string OutsideDir { get; }
        public int Port { get; }
        public string Username { get; }
        public string HostKeyBase64 { get; }
        public string HostKeyFingerprint { get; }
        public string UserPrivateKeyPem { get; }
        public string UserPublicKeyLine { get; }

        private EphemeralSshd(
            Process sshd,
            string tempDir,
            string rootPath,
            string outsideDir,
            int port,
            string username,
            string hostKeyBase64,
            string hostKeyFingerprint,
            string userPrivateKeyPem,
            string userPublicKeyLine)
        {
            _sshd = sshd;
            TempDir = tempDir;
            RootPath = rootPath;
            OutsideDir = outsideDir;
            Port = port;
            Username = username;
            HostKeyBase64 = hostKeyBase64;
            HostKeyFingerprint = hostKeyFingerprint;
            UserPrivateKeyPem = userPrivateKeyPem;
            UserPublicKeyLine = userPublicKeyLine;
        }

        public static async Task<EphemeralSshd> StartAsync()
        {
            var tempDir = Path.Combine("/tmp", $"ms-sshd-test-{Guid.NewGuid():N}");
            var rootPath = Path.Combine(tempDir, "workspace");
            var outsideDir = Path.Combine(tempDir, "outside");
            CreateDir(tempDir);
            CreateDir(rootPath);
            CreateDir(outsideDir);

            var (hostPriv, hostPub) = SshKeyGen.GenerateEd25519("sshd-test-host");
            var (userPriv, userPub) = SshKeyGen.GenerateEd25519("sshd-test-user");

            var hostKeyPath = Path.Combine(tempDir, "ssh_host_ed25519_key");
            var authorizedKeysPath = Path.Combine(tempDir, "authorized_keys");
            var configPath = Path.Combine(tempDir, "sshd_config");
            var pidPath = Path.Combine(tempDir, "sshd.pid");

            await WritePrivateFileAsync(hostKeyPath, hostPriv);
            await WritePrivateFileAsync(hostKeyPath + ".pub", hostPub + "\n");
            await WritePrivateFileAsync(authorizedKeysPath, userPub + "\n");

            var hostPubParts = hostPub.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var hostKeyBase64 = hostPubParts[1];
            var hostKeyFingerprint = SshWorkspaceTarget.ComputeHostKeyFingerprint(hostKeyBase64);

            var port = AllocateFreePort();
            var username = Environment.UserName;

            var cfg = $"""
Port {port}
ListenAddress 127.0.0.1
HostKey {hostKeyPath}
PidFile {pidPath}
AuthorizedKeysFile {authorizedKeysPath}
StrictModes no
PubkeyAuthentication yes
PasswordAuthentication no
KbdInteractiveAuthentication no
ChallengeResponseAuthentication no
UsePAM no
PermitRootLogin no
AllowUsers {username}
AllowTcpForwarding yes
X11Forwarding no
PrintMotd no
LogLevel ERROR
""";
            await WritePrivateFileAsync(configPath, cfg);

            var psi = new ProcessStartInfo
            {
                FileName = SshdPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-D");
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(configPath);

            var sshd = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start sshd.");

            try
            {
                await WaitForTcpAsync(IPAddress.Loopback, port, TimeSpan.FromSeconds(5), sshd);
            }
            catch
            {
                var err = await sshd.StandardError.ReadToEndAsync();
                try { sshd.Kill(entireProcessTree: true); } catch { }
                sshd.Dispose();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
                throw new InvalidOperationException($"sshd failed to listen on port {port}: {err}");
            }

            return new EphemeralSshd(sshd, tempDir, rootPath, outsideDir, port, username, hostKeyBase64, hostKeyFingerprint, userPriv, userPub);
        }

        public SshWorkspaceTarget CreateTarget(string? overrideHostKeyBase64 = null)
        {
            var b64 = overrideHostKeyBase64 ?? HostKeyBase64;
            return new SshWorkspaceTarget
            {
                Id = Guid.NewGuid(),
                OrgId = Guid.NewGuid(),
                OwnerPersonId = Guid.NewGuid(),
                Name = "local-sshd",
                Host = "127.0.0.1",
                Port = Port,
                Username = Username,
                RootPath = RootPath,
                PinnedHostKeyType = "ssh-ed25519",
                PinnedHostKeyBase64 = b64,
                PinnedHostKeyFingerprint = SshWorkspaceTarget.ComputeHostKeyFingerprint(b64),
                IsInternalHost = true,
                PinnedAddresses = ["127.0.0.1"],
            };
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_sshd.HasExited)
                    _sshd.Kill(entireProcessTree: true);
                await _sshd.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch { }
            _sshd.Dispose();
            try
            {
                if (Directory.Exists(TempDir))
                    Directory.Delete(TempDir, recursive: true);
            }
            catch { }
        }

        private static void CreateDir(string path)
        {
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else
                Directory.CreateDirectory(path);
        }

        private static async Task WritePrivateFileAsync(string path, string content)
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var fs = new FileStream(path, opts);
            var bytes = Encoding.UTF8.GetBytes(content);
            await fs.WriteAsync(bytes);
        }

        private static int AllocateFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static async Task WaitForTcpAsync(IPAddress ip, int port, TimeSpan timeout, Process sshd)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (sshd.HasExited)
                    throw new InvalidOperationException($"sshd exited early with code {sshd.ExitCode}");

                try
                {
                    using var client = new TcpClient();
                    await client.ConnectAsync(ip, port);
                    return;
                }
                catch (SocketException)
                {
                    await Task.Delay(50);
                }
            }
            throw new TimeoutException($"Timed out waiting for sshd on {ip}:{port}");
        }
    }

    private static bool CanRunRealSshd() =>
        OperatingSystem.IsLinux() && File.Exists(SshdPath) && File.Exists("/usr/bin/ssh") && File.Exists("/usr/bin/ssh-keyscan");

    [Fact]
    public async Task Real_Sshd_EndToEnd_Probe_Auth_Tofu_Files_Symlinks_Processes_Tunnel_And_SafeDelete()
    {
        if (!CanRunRealSshd())
            return;

        await using var sshd = await EphemeralSshd.StartAsync();

        var prober = new SshHostProber(
            new LoopbackResolver(),
            GuardFloor.None,
            (_, _, _, _) => Task.FromResult<InternalDestination?>(null),
            allowLoopbackForTests: true);

        // 1. TOFU Probe extracts exact SHA256 fingerprint
        var probe = await prober.ProbeAsync(Guid.NewGuid(), "127.0.0.1", sshd.Port, isPersonal: true, allowSelfHost: false, CancellationToken.None);
        probe.KeyType.ShouldBe("ssh-ed25519");
        probe.KeyBase64.ShouldBe(sshd.HostKeyBase64);
        probe.Fingerprint.ShouldBe(sshd.HostKeyFingerprint);
        probe.IsInternalHost.ShouldBeTrue();
        probe.ResolvedAddresses.ShouldBe(["127.0.0.1"]);

        // 2. TestConnection succeeds using zero-disk LocalSshAgentSocket
        var target = sshd.CreateTarget();
        var connOk = await prober.TestConnectionAsync(target, sshd.UserPrivateKeyPem, CancellationToken.None);
        connOk.Ok.ShouldBeTrue(connOk.Message);
        connOk.VerifiedAt.ShouldNotBeNull();

        // 3. TOFU host-key mismatch hard-fails!
        var (_, wrongPub) = SshKeyGen.GenerateEd25519("wrong-host");
        var wrongB64 = wrongPub.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
        var mismatchedTarget = sshd.CreateTarget(overrideHostKeyBase64: wrongB64);
        var connMismatch = await prober.TestConnectionAsync(mismatchedTarget, sshd.UserPrivateKeyPem, CancellationToken.None);
        connMismatch.Ok.ShouldBeFalse();

        // Create SshSandboxClient backed by in-memory key opener
        var client = new SshSandboxClient(prober, (_, _) => Task.FromResult<string?>(sshd.UserPrivateKeyPem));
        var binding = new WorkspaceBinding
        {
            Id = Guid.NewGuid(),
            OrgId = target.OrgId,
            WorkspaceKey = WorkspaceKey.ForPerson(target.OwnerPersonId!.Value, "codex"),
            TargetKind = WorkspaceTargetKind.SshHost,
            OwnerPersonId = target.OwnerPersonId!.Value,
            SshTargetId = target.Id,
        };

        // 4. RunAsync + SecretEnvironment hard-refusal
        var run = await client.RunAsync(target, binding, new RunRequest("pwd && cat", "hello-ssh\n", 15), CancellationToken.None);
        run.ExitCode.ShouldBe(0);
        run.Stdout.ShouldContain(sshd.RootPath);
        run.Stdout.ShouldContain("hello-ssh");

        await Should.ThrowAsync<SandboxBadRequestException>(() =>
            client.RunAsync(
                target,
                binding,
                new RunRequest("env", null, 10, SecretEnvironment: new Dictionary<string, string> { ["TOKEN"] = "secret" }),
                CancellationToken.None));

        // 5. Write / Read / Edit / List / Search / Usage / Export
        await client.WriteFileAsync(target, binding, "notes/hello.txt", new WriteFileRequest("line 1\nneedle alpha\nline 3\n"), CancellationToken.None);
        var read = await client.ReadFileAsync(target, binding, "notes/hello.txt", CancellationToken.None);
        read.ShouldNotBeNull();
        read.Binary.ShouldBeFalse();
        read.Text.ShouldBe("line 1\nneedle alpha\nline 3\n");

        var missing = await client.ReadFileAsync(target, binding, "does-not-exist.txt", CancellationToken.None);
        missing.ShouldBeNull();

        var edited = await client.EditFileAsync(target, binding, "notes/hello.txt", new EditFileRequest("needle alpha", "needle beta"), CancellationToken.None);
        edited.Outcome.ShouldBe(EditFileOutcome.Applied);
        edited.Replacements.ShouldBe(1);
        edited.FirstLine.ShouldBe(2);

        var listing = await client.ListAsync(target, binding, "notes", CancellationToken.None);
        listing.ShouldNotBeNull();
        listing.Entries.ShouldContain(e => e.Name == "hello.txt" && e.Kind == "file");

        var search = await client.SearchFilesAsync(target, binding, new SearchFilesRequest(".", "needle beta", Literal: true), CancellationToken.None);
        search.Matches.ShouldContain(m => m.Path == "notes/hello.txt" && m.Line == 2);

        var usage = await client.UsageAsync(target, binding, CancellationToken.None);
        usage.Files.ShouldBeGreaterThanOrEqualTo(1);
        usage.Bytes.ShouldBeGreaterThan(0);

        await using (var export = await client.ExportAsync(target, binding, "notes/hello.txt", 1024 * 1024, CancellationToken.None))
        {
            export.ShouldNotBeNull();
            using var reader = new StreamReader(export.Content);
            (await reader.ReadToEndAsync()).ShouldContain("needle beta");
        }

        // 6. Symlink escape rejection!
        var outsideSecret = Path.Combine(sshd.OutsideDir, "secret.txt");
        await File.WriteAllTextAsync(outsideSecret, "TOP-SECRET-OUTSIDE");
        File.CreateSymbolicLink(Path.Combine(sshd.RootPath, "evil-file.txt"), outsideSecret);
        File.CreateSymbolicLink(Path.Combine(sshd.RootPath, "evil-dir"), sshd.OutsideDir);

        await Should.ThrowAsync<SandboxBadRequestException>(() =>
            client.ReadFileAsync(target, binding, "evil-file.txt", CancellationToken.None));
        await Should.ThrowAsync<SandboxBadRequestException>(() =>
            client.WriteFileAsync(target, binding, "evil-file.txt", new WriteFileRequest("overwrite"), CancellationToken.None));
        await Should.ThrowAsync<SandboxBadRequestException>(() =>
            client.ExportAsync(target, binding, "evil-file.txt", 1024, CancellationToken.None));
        await Should.ThrowAsync<SandboxBadRequestException>(() =>
            client.ReadFileAsync(target, binding, "evil-dir/secret.txt", CancellationToken.None));
        await Should.ThrowAsync<SandboxBadRequestException>(() =>
            client.ListAsync(target, binding, "evil-dir", CancellationToken.None));

        var escapeSearch = await client.SearchFilesAsync(target, binding, new SearchFilesRequest(".", "TOP-SECRET-OUTSIDE", Literal: true), CancellationToken.None);
        escapeSearch.Matches.ShouldBeEmpty();

        // 7. Background processes: start, list, logs, input, kill
        var proc = await client.StartProcessAsync(target, binding, new StartProcessRequest("echo boot; cat", Name: "echoer"), CancellationToken.None);
        proc.Process.Status.ShouldBe(BackgroundProcessStatuses.Running);

        await Task.Delay(250);
        var procList = await client.ListProcessesAsync(target, binding, CancellationToken.None);
        procList.Processes.ShouldContain(p => p.Id == proc.Process.Id && p.Status == BackgroundProcessStatuses.Running);

        var sent = await client.SendProcessInputAsync(target, binding, proc.Process.Id, new ProcessInputRequest("ping-from-meshstead\n"), CancellationToken.None);
        sent.ShouldBeTrue();

        await Task.Delay(250);
        var logs = await client.GetProcessAsync(target, binding, proc.Process.Id, 50, CancellationToken.None);
        logs.ShouldNotBeNull();
        logs.Stdout.ShouldContain("boot");
        logs.Stdout.ShouldContain("ping-from-meshstead");

        var killed = await client.KillProcessAsync(target, binding, proc.Process.Id, CancellationToken.None);
        killed.ShouldNotBeNull();
        killed.Status.ShouldBe(BackgroundProcessStatuses.Killed);

        // 8. OpenTcpAsync over ssh -W 127.0.0.1:<port>
        using var echoListener = new TcpListener(IPAddress.Loopback, 0);
        echoListener.Start();
        var echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;
        using var echoCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var echoTask = Task.Run(async () =>
        {
            using var accepted = await echoListener.AcceptTcpClientAsync(echoCts.Token);
            await using var ns = accepted.GetStream();
            var buf = new byte[64];
            var n = await ns.ReadAsync(buf, echoCts.Token);
            var reply = Encoding.UTF8.GetBytes("ECHO:" + Encoding.UTF8.GetString(buf, 0, n));
            await ns.WriteAsync(reply, echoCts.Token);
            await ns.FlushAsync(echoCts.Token);
        });

        await using (var tunnel = await client.OpenTcpAsync(target, binding, echoPort, CancellationToken.None))
        {
            var payload = Encoding.UTF8.GetBytes("tunnel-ok");
            await tunnel.WriteAsync(payload);
            await tunnel.FlushAsync();

            var resp = new byte[64];
            var readLen = await tunnel.ReadAsync(resp.AsMemory(0, resp.Length)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Encoding.UTF8.GetString(resp, 0, readLen).ShouldBe("ECHO:tunnel-ok");
        }
        await echoTask.WaitAsync(TimeSpan.FromSeconds(5));

        // 9. DeleteWorkspaceAsync NEVER deletes RootPath or its files!
        await client.DeleteWorkspaceAsync(target, binding, CancellationToken.None);
        Directory.Exists(sshd.RootPath).ShouldBeTrue();
        File.Exists(Path.Combine(sshd.RootPath, "notes/hello.txt")).ShouldBeTrue();
    }
}
