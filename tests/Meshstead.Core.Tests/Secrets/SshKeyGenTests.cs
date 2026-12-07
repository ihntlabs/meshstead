using System.Diagnostics;
using Meshstead.Secrets;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Secrets;

public class SshKeyGenTests
{
    [Fact]
    public void generate_p256_produces_valid_pem_and_openssh_public_key_matching_ssh_keygen()
    {
        var (privatePem, publicKey) = SshKeyGen.GenerateP256("meshstead-homelab_ssh");

        privatePem.ShouldStartWith("-----BEGIN EC PRIVATE KEY-----\n");
        privatePem.ShouldContain("\n-----END EC PRIVATE KEY-----\n");
        publicKey.ShouldStartWith("ecdsa-sha2-nistp256 ");
        publicKey.ShouldEndWith(" meshstead-homelab_ssh");

        // Verify with system ssh-keygen -y when installed so the OpenSSH wire encoding is proven byte-exact.
        var temp = Path.Combine(Path.GetTempPath(), $"meshstead-keytest-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(temp, privatePem);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            using var proc = Process.Start(new ProcessStartInfo("ssh-keygen", ["-y", "-f", temp])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            proc.ShouldNotBeNull();
            var derived = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit();
            proc.ExitCode.ShouldBe(0);

            var expectedBlob = publicKey.Split(' ')[1];
            var derivedBlob = derived.Split(' ')[1];
            derivedBlob.ShouldBe(expectedBlob);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    [Fact]
    public void try_validate_private_key_accepts_pem_and_rejects_public_keys()
    {
        var (privatePem, publicKey) = SshKeyGen.GenerateP256("test");

        SshKeyGen.TryValidatePrivateKey("  " + privatePem.Replace("\n", "\r\n") + "  ", out var normalized, out var err).ShouldBeTrue(err);
        normalized.ShouldBe(privatePem);
        err.ShouldBeNull();

        SshKeyGen.TryValidatePrivateKey(publicKey, out _, out var pubErr).ShouldBeFalse();
        pubErr.ShouldNotBeNullOrWhiteSpace();
        pubErr.ShouldContain("public key");

        SshKeyGen.TryValidatePrivateKey("not a key", out _, out var badErr).ShouldBeFalse();
        badErr.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void scrub_fragments_yields_full_key_and_inner_lines()
    {
        var (privatePem, _) = SshKeyGen.GenerateP256("test");
        var fragments = SshKeyGen.ScrubFragments(privatePem).ToList();

        fragments.ShouldContain(privatePem);
        var innerLines = privatePem.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith("-----", StringComparison.Ordinal) && l.Length >= 16)
            .ToList();
        innerLines.ShouldNotBeEmpty();
        foreach (var line in innerLines)
            fragments.ShouldContain(line);
    }

    [Fact]
    public void user_secret_rules_expand_ssh_key_env_vars_and_filename()
    {
        UserSecretRules.TryParseKind("ssh_key", out var parsed).ShouldBeTrue();
        parsed.ShouldBe(UserSecretKind.SshKey);
        UserSecretRules.ToWireKind(UserSecretKind.SshKey).ShouldBe("ssh_key");

        var withoutUser = new UserSecret { Name = "HOMELAB_SSH", Kind = UserSecretKind.SshKey };
        UserSecretRules.EnvVarsFor(withoutUser.Name, withoutUser.Kind, withoutUser.Username).ShouldBe(["HOMELAB_SSH_FILE"]);
        UserSecretRules.BuildEnvironment(withoutUser, "PEM").ShouldBe([("HOMELAB_SSH", "PEM")]);

        var withUser = new UserSecret { Name = "HOMELAB_SSH", Kind = UserSecretKind.SshKey, Username = "patchbot" };
        UserSecretRules.EnvVarsFor(withUser.Name, withUser.Kind, withUser.Username)
            .ShouldBe(["HOMELAB_SSH_FILE", "HOMELAB_SSH_USERNAME"]);
        UserSecretRules.BuildEnvironment(withUser, "PEM")
            .ShouldBe([("HOMELAB_SSH", "PEM"), ("HOMELAB_SSH_USERNAME", "patchbot")]);
    }

    [Fact]
    public async Task wrap_with_ssh_keys_materializes_0600_file_unsets_raw_var_preserves_exit_and_cleans_up()
    {
        var (privatePem, _) = SshKeyGen.GenerateP256("wrap-test");
        var wrapped = CommandRun.WrapWithSshKeys(
            """echo "file=$HOMELAB_SSH_FILE"; echo "raw=${HOMELAB_SSH:-unset}"; echo "keys=$MESHSTEAD_SSH_KEYS"; stat -c '%a' "$HOMELAB_SSH_FILE"; exit 7""",
            ["HOMELAB_SSH"]);

        var psi = new ProcessStartInfo("bash", ["--noprofile", "--norc", "-c", wrapped])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["HOMELAB_SSH"] = privatePem;

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();

        proc.ExitCode.ShouldBe(7);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldStartWith("file=/tmp/meshstead-ssh.");
        var keyFile = lines[0]["file=".Length..];
        lines[1].ShouldBe("raw=unset");
        lines[2].ShouldBe($"keys={keyFile}");
        lines[3].ShouldBe("600");
        File.Exists(keyFile).ShouldBeFalse("temporary SSH key directory must be removed on exit");
        Directory.Exists(Path.GetDirectoryName(keyFile)!).ShouldBeFalse();
    }

    [Fact]
    public void generate_ed25519_matches_rfc8032_vector_and_ssh_keygen()
    {
        // RFC 8032 §7.1 test vector 1
        var seed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        var expectedPub = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
        SshKeyGen.DeriveEd25519PublicKey(seed).ShouldBe(expectedPub);

        var (priv, pub) = SshKeyGen.GenerateEd25519("meshstead-homelab");
        priv.ShouldStartWith("-----BEGIN OPENSSH PRIVATE KEY-----\n");
        pub.ShouldStartWith("ssh-ed25519 ");
        pub.ShouldEndWith(" meshstead-homelab");

        SshKeyGen.TryExtractPublicKey(priv, out var extracted).ShouldBeTrue();
        extracted.ShouldNotBeNull();
        extracted!.Split(' ')[1].ShouldBe(pub.Split(' ')[1]);

        var temp = Path.Combine(Path.GetTempPath(), $"meshstead-ed25519-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(temp, priv);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            using var proc = Process.Start(new ProcessStartInfo("ssh-keygen", ["-y", "-f", temp])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var derived = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit();
            proc.ExitCode.ShouldBe(0);
            derived.Split(' ')[1].ShouldBe(pub.Split(' ')[1]);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    [Fact]
    public void try_validate_private_key_rejects_passphrase_protected_keys()
    {
        var encryptedLegacy = "-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00112233\nAAAA\n-----END RSA PRIVATE KEY-----\n";
        SshKeyGen.TryValidatePrivateKey(encryptedLegacy, out _, out var err1).ShouldBeFalse();
        err1.ShouldNotBeNull();
        err1.ShouldContain("Passphrase-protected");

        // OpenSSH v1 key with ciphername="aes256-ctr"
        using var ms = new MemoryStream();
        ms.Write("openssh-key-v1\0"u8);
        void WriteStr(string s)
        {
            var b = System.Text.Encoding.ASCII.GetBytes(s);
            Span<byte> len = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, (uint)b.Length);
            ms.Write(len);
            ms.Write(b);
        }
        WriteStr("aes256-ctr");
        WriteStr("bcrypt");
        WriteStr("");
        ms.Write(new byte[4]);
        var encryptedOpenSsh = $"-----BEGIN OPENSSH PRIVATE KEY-----\n{Convert.ToBase64String(ms.ToArray())}\n-----END OPENSSH PRIVATE KEY-----\n";
        SshKeyGen.TryValidatePrivateKey(encryptedOpenSsh, out _, out var err2).ShouldBeFalse();
        err2.ShouldNotBeNull();
        err2.ShouldContain("Passphrase-protected");
    }

    [Fact]
    public async Task wrap_with_ssh_keys_writes_ssh_config_and_expands_proxy_port()
    {
        var (priv, _) = SshKeyGen.GenerateEd25519("cfg-test");
        var cfg = NetworkEndpointHelper.BuildSshHostsConfig(
            [new InternalDestination { Host = "10.0.0.12", Port = 22, Alias = "pve1", SshUser = "root" }],
            defaultKeyUser: "patchbot");
        var wrapped = CommandRun.WrapWithSshKeys(
            """echo "cfg=$MESHSTEAD_SSH_CONFIG"; grep -E 'Host pve1|User root|proxyport=41234' "$MESHSTEAD_SSH_CONFIG" """,
            ["HOMELAB_SSH"],
            cfg);

        var psi = new ProcessStartInfo("bash", ["--noprofile", "--norc", "-c", wrapped])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["HOMELAB_SSH"] = priv;
        psi.Environment["MESHSTEAD_PROXY_PORT"] = "41234";

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();

        proc.ExitCode.ShouldBe(0);
        stdout.ShouldContain("Host pve1");
        stdout.ShouldContain("User root");
        stdout.ShouldContain("proxyport=41234");
    }

    [Fact]
    public async Task wrap_with_ssh_keys_brokered_agent_sets_env_ssh_config_and_exits_cleanly()
    {
        var (_, pubLine) = SshKeyGen.GenerateEd25519("broker-bash-test");
        var cfg = NetworkEndpointHelper.BuildSshHostsConfig(
            [new InternalDestination { Host = "10.0.0.100", Port = 22, Alias = "mini-pc", SshUser = "root" }],
            defaultKeyUser: "root");
        var brokered = new BrokeredSshKey("HOMELAB_SSH", pubLine, "root");
        var agentHost = SshAgentBroker.HostFor(Guid.NewGuid());
        var wrapped = CommandRun.WrapWithSshKeys(
            """
            echo "dir=$__ms_ssh_dir"
            echo "sock=$SSH_AUTH_SOCK"
            echo "cfg=$MESHSTEAD_SSH_CONFIG"
            echo "pub=$(cat "$HOMELAB_SSH_FILE")"
            command -v ssh
            grep -E 'Host mini-pc|User root' "$MESHSTEAD_SSH_CONFIG"
            """,
            [],
            cfg,
            agentHost,
            [brokered]);

        var psi = new ProcessStartInfo("bash", ["--noprofile", "--norc", "-c", wrapped])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
        await proc.WaitForExitAsync(cts.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        proc.ExitCode.ShouldBe(0, stderr);
        stdout.ShouldContain("dir=/tmp/meshstead-ssh.");
        stdout.ShouldContain("sock=/tmp/meshstead-ssh.");
        stdout.ShouldContain("/agent.sock");
        stdout.ShouldContain("cfg=/tmp/meshstead-ssh.");
        stdout.ShouldContain("/ssh_config");
        stdout.ShouldContain(pubLine);
        stdout.ShouldContain("Host mini-pc");
        stdout.ShouldContain("User root");
        stdout.ShouldContain("/bin/ssh");

        var dirLine = stdout.Split('\n').First(l => l.StartsWith("dir=", StringComparison.Ordinal));
        var dirPath = dirLine["dir=".Length..].Trim();
        Directory.Exists(dirPath).ShouldBeFalse();
    }

    [Fact]
    public void build_ssh_hosts_config_emits_per_host_identity_file_only_when_active()
    {
        var destinations = new[]
        {
            new InternalDestination { Host = "10.0.0.100", Port = 22, Alias = "mini-pc", SshUser = "root", SshKey = "PROXMOX_SSH" },
            new InternalDestination { Host = "10.0.0.12", Port = 22, Alias = "nas", SshUser = "jeff", SshKey = "NAS_SSH" },
        };
        var active = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PROXMOX_SSH"] = "PROXMOX_SSH.pub",
        };

        var cfg = NetworkEndpointHelper.BuildSshHostsConfig(destinations, defaultKeyUser: null, activeKeyFiles: active);
        cfg.ShouldNotBeNull();
        cfg.ShouldContain("Host mini-pc");
        cfg.ShouldContain($"IdentityFile {NetworkEndpointHelper.SshDirPlaceholder}/PROXMOX_SSH.pub");
        cfg.ShouldContain("IdentitiesOnly yes");
        cfg.ShouldNotContain("NAS_SSH");
    }
}
