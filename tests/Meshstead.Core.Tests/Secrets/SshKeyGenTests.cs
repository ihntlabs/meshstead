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
}
