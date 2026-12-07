using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Meshstead.Core.Tests.Egress;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Shouldly;

namespace Meshstead.Core.Tests.Secrets;

public sealed class SshAgentBrokerTests
{
    [Fact]
    public void rfc8032_section7_1_ed25519_test_vectors_match_byte_for_byte()
    {
        // RFC 8032 §7.1 TEST 1 (empty message)
        var sk1 = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        var pk1 = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
        var expectedSig1 = Convert.FromHexString(
            "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e06522490155" +
            "5fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");

        SshKeyGen.DeriveEd25519PublicKey(sk1).ShouldBe(pk1);
        SshKeyGen.SignEd25519(sk1, pk1, ReadOnlySpan<byte>.Empty).ShouldBe(expectedSig1);

        // RFC 8032 §7.1 TEST 2 (1-byte message 0x72)
        var sk2 = Convert.FromHexString("4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb");
        var pk2 = Convert.FromHexString("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
        var msg2 = Convert.FromHexString("72");
        var expectedSig2 = Convert.FromHexString(
            "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da" +
            "085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");

        SshKeyGen.DeriveEd25519PublicKey(sk2).ShouldBe(pk2);
        SshKeyGen.SignEd25519(sk2, pk2, msg2).ShouldBe(expectedSig2);
    }

    [Fact]
    public void signer_parses_ed25519_ecdsa_and_rsa_and_zeros_on_dispose()
    {
        var (edPriv, edPubLine) = SshKeyGen.GenerateEd25519("ed-comment");
        SshSignerKey.TryParse(edPriv, "fallback", out var edSigner).ShouldBeTrue();
        edSigner.ShouldNotBeNull();
        edSigner.KeyType.ShouldBe("ssh-ed25519");
        edSigner.PublicKeyLine.ShouldBe(edPubLine);
        var edSig = edSigner.Sign("hello-ssh"u8, 0);
        edSig.ShouldNotBeNull();
        edSigner.Dispose();
        edSigner.IsDisposed.ShouldBeTrue();
        edSigner.Sign("hello-ssh"u8, 0).ShouldBeNull();

        // ECDSA P-256 SEC1 PEM
        var (ecPriv, ecPubLine) = SshKeyGen.GenerateP256("ec-comment");
        SshSignerKey.TryParse(ecPriv, "ec-comment", out var ecSigner).ShouldBeTrue();
        ecSigner.ShouldNotBeNull();
        using (ecSigner)
        {
            ecSigner.KeyType.ShouldBe("ecdsa-sha2-nistp256");
            ecSigner.PublicKeyLine.ShouldBe(ecPubLine);
            ecSigner.Sign("hello-ec"u8, 0).ShouldNotBeNull();
        }

        // ECDSA P-384 PKCS#8 PEM
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var p384Pem = p384.ExportPkcs8PrivateKeyPem();
        SshSignerKey.TryParse(p384Pem, "p384", out var p384Signer).ShouldBeTrue();
        p384Signer.ShouldNotBeNull();
        using (p384Signer)
        {
            p384Signer.KeyType.ShouldBe("ecdsa-sha2-nistp384");
            p384Signer.Sign("hello-p384"u8, 0).ShouldNotBeNull();
        }

        // RSA-2048 PKCS#1 PEM with sha2-256 and sha2-512 flags
        using var rsa = RSA.Create(2048);
        var rsaPem = rsa.ExportRSAPrivateKeyPem();
        SshSignerKey.TryParse(rsaPem, "rsa-key", out var rsaSigner).ShouldBeTrue();
        rsaSigner.ShouldNotBeNull();
        using (rsaSigner)
        {
            rsaSigner.KeyType.ShouldBe("ssh-rsa");
            var sig256 = rsaSigner.Sign("hello-rsa"u8, SshSignerKey.RsaSha2_256Flag);
            sig256.ShouldNotBeNull();
            var off = 0;
            SshKeyGen.TryReadSshString(sig256, ref off, out var alg256).ShouldBeTrue();
            Encoding.ASCII.GetString(alg256).ShouldBe("rsa-sha2-256");
            SshKeyGen.TryReadSshString(sig256, ref off, out var rawSig256).ShouldBeTrue();
            rsa.VerifyData("hello-rsa"u8, rawSig256, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).ShouldBeTrue();

            var sig512 = rsaSigner.Sign("hello-rsa"u8, SshSignerKey.RsaSha2_512Flag);
            sig512.ShouldNotBeNull();
            off = 0;
            SshKeyGen.TryReadSshString(sig512, ref off, out var alg512).ShouldBeTrue();
            Encoding.ASCII.GetString(alg512).ShouldBe("rsa-sha2-512");
            SshKeyGen.TryReadSshString(sig512, ref off, out var rawSig512).ShouldBeTrue();
            rsa.VerifyData("hello-rsa"u8, rawSig512, HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task real_openssh_ssh_add_and_ssh_keygen_sign_verify_over_brokered_egress_tunnel()
    {
        var (edPriv, edPubLine) = SshKeyGen.GenerateEd25519("broker-ed25519");
        var (ecPriv, ecPubLine) = SshKeyGen.GenerateP256("broker-ecdsa");
        using var rsa = RSA.Create(2048);
        var rsaPriv = rsa.ExportRSAPrivateKeyPem();

        SshSignerKey.TryParse(edPriv, "broker-ed25519", out var edSigner).ShouldBeTrue();
        SshSignerKey.TryParse(ecPriv, "broker-ecdsa", out var ecSigner).ShouldBeTrue();
        SshSignerKey.TryParse(rsaPriv, "broker-rsa", out var rsaSigner).ShouldBeTrue();
        var rsaPubLine = rsaSigner!.PublicKeyLine;

        await using var harness = await EgressHarness.StartAsync();
        harness.Policies.Policy = new EgressPolicy(OrgOn: true, Allowlists: [new HashSet<string> { "only.example" }]);

        using var lease = new SshAgentLease([edSigner!, ecSigner!, rsaSigner!]);
        using var window = await harness.Windows.OpenAsync(
            EgressHarness.Person,
            EgressHarness.Org,
            EgressHarness.Private,
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            lease,
            CancellationToken.None);

        var tempDir = Directory.CreateTempSubdirectory("ms-ssh-broker-test-");
        try
        {
            var sockPath = Path.Combine(tempDir.FullName, "agent.sock");
            using var unixListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            unixListener.Bind(new UnixDomainSocketEndPoint(sockPath));
            unixListener.Listen(8);

            using var bridgeCts = new CancellationTokenSource();
            var bridgeTask = Task.Run(async () =>
            {
                while (!bridgeCts.IsCancellationRequested)
                {
                    Socket clientSock;
                    try
                    {
                        clientSock = await unixListener.AcceptAsync(bridgeCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await using var localStream = new NetworkStream(clientSock, ownsSocket: true);
                            using var upstreamTcp = new TcpClient();
                            await upstreamTcp.ConnectAsync(harness.Endpoint.Address, harness.Endpoint.Port, bridgeCts.Token);
                            await using var upstreamStream = upstreamTcp.GetStream();
                            var preamble = Encoding.ASCII.GetBytes(
                                EgressHarness.Preamble(EgressHarness.Person, lease.VirtualHost, 22));
                            await upstreamStream.WriteAsync(preamble, bridgeCts.Token);
                            await upstreamStream.FlushAsync(bridgeCts.Token);

                            var answerBuf = new byte[128];
                            var answerLen = await ReadLineAsync(upstreamStream, answerBuf, bridgeCts.Token);
                            var answer = Encoding.ASCII.GetString(answerBuf, 0, answerLen).TrimEnd('\r', '\n');
                            if (answer != "OK") return;

                            var t1 = localStream.CopyToAsync(upstreamStream, bridgeCts.Token);
                            var t2 = upstreamStream.CopyToAsync(localStream, bridgeCts.Token);
                            await Task.WhenAny(t1, t2);
                        }
                        catch
                        {
                            // Test shutdown.
                        }
                    }, bridgeCts.Token);
                }
            }, bridgeCts.Token);

            // 1. ssh-add -L lists all 3 brokered keys
            var (listExit, listOut, listErr) = await RunCliAsync("ssh-add", ["-L"], sockPath);
            listExit.ShouldBe(0, listErr);
            listOut.ShouldContain(edPubLine);
            listOut.ShouldContain(ecPubLine);
            listOut.ShouldContain(rsaPubLine);

            // 2. ssh-keygen -Y sign & verify for Ed25519, ECDSA, and RSA using ONLY .pub files (no private key on disk)
            var payloadFile = Path.Combine(tempDir.FullName, "payload.txt");
            await File.WriteAllTextAsync(payloadFile, "meshstead-wave2-signing-test\n");
            var allowedSigners = Path.Combine(tempDir.FullName, "allowed_signers");
            await File.WriteAllTextAsync(allowedSigners,
                $"test@meshstead {edPubLine}\ntest@meshstead {ecPubLine}\ntest@meshstead {rsaPubLine}\n");

            foreach (var (name, pubLine) in new[] { ("ed", edPubLine), ("ec", ecPubLine), ("rsa", rsaPubLine) })
            {
                var pubFile = Path.Combine(tempDir.FullName, $"{name}.pub");
                await File.WriteAllTextAsync(pubFile, pubLine + "\n");
                var (signExit, _, signErr) = await RunCliAsync(
                    "ssh-keygen", ["-Y", "sign", "-f", pubFile, "-n", "file", payloadFile], sockPath);
                signExit.ShouldBe(0, $"{name} sign failed: {signErr}");

                var sigFile = payloadFile + ".sig";
                File.Exists(sigFile).ShouldBeTrue();
                var (verifyExit, _, verifyErr) = await RunCliAsync(
                    "ssh-keygen", ["-Y", "verify", "-f", allowedSigners, "-I", "test@meshstead", "-n", "file", "-s", sigFile],
                    sockPath, stdinText: "meshstead-wave2-signing-test\n");
                verifyExit.ShouldBe(0, $"{name} verify failed: {verifyErr}");
                File.Delete(sigFile);
            }

            // Internal ssh-agent tunnel never called Dial and left zero rows on window.Record
            harness.Dial.Calls.ShouldBeEmpty();
            window.Record.IsEmpty.ShouldBeTrue();

            bridgeCts.Cancel();
            unixListener.Dispose();
            await bridgeTask;
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task wrong_lease_unknown_opcode_and_window_close_fail_closed()
    {
        var (edPriv, _) = SshKeyGen.GenerateEd25519("fail-closed");
        SshSignerKey.TryParse(edPriv, "fc", out var edSigner).ShouldBeTrue();

        await using var harness = await EgressHarness.StartAsync();
        harness.Policies.Policy = new EgressPolicy(OrgOn: true);

        using var lease = new SshAgentLease([edSigner!]);
        using var window = await harness.Windows.OpenAsync(
            EgressHarness.Person,
            EgressHarness.Org,
            EgressHarness.Private,
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            lease,
            CancellationToken.None);

        // Wrong lease id is refused NotAllowed
        using (var wrongClient = new TcpClient())
        {
            await wrongClient.ConnectAsync(harness.Endpoint.Address, harness.Endpoint.Port);
            await using var s = wrongClient.GetStream();
            var wrongHost = SshAgentBroker.HostFor(Guid.NewGuid());
            await s.WriteAsync(Encoding.ASCII.GetBytes(EgressHarness.Preamble(EgressHarness.Person, wrongHost, 22)));
            var buf = new byte[128];
            var n = await ReadLineAsync(s, buf, CancellationToken.None);
            Encoding.ASCII.GetString(buf, 0, n).TrimEnd('\r', '\n').ShouldBe("NO NotAllowed");
        }

        // Live lease rejects unknown opcode with SSH_AGENT_FAILURE (5) and cuts on window.Dispose()
        using var okClient = new TcpClient();
        await okClient.ConnectAsync(harness.Endpoint.Address, harness.Endpoint.Port);
        await using var okStream = okClient.GetStream();
        await okStream.WriteAsync(Encoding.ASCII.GetBytes(EgressHarness.Preamble(EgressHarness.Person, lease.VirtualHost, 22)));
        var okBuf = new byte[64];
        var okLen = await ReadLineAsync(okStream, okBuf, CancellationToken.None);
        Encoding.ASCII.GetString(okBuf, 0, okLen).TrimEnd('\r', '\n').ShouldBe("OK");

        // Send SSH_AGENTC_LOCK (22) -> expect length=1, opcode=5 (SSH_AGENT_FAILURE)
        await okStream.WriteAsync(new byte[] { 0, 0, 0, 1, 22 });
        var resp = new byte[5];
        var total = 0;
        while (total < 5)
        {
            var r = await okStream.ReadAsync(resp.AsMemory(total, 5 - total));
            r.ShouldBeGreaterThan(0);
            total += r;
        }
        BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(0, 4)).ShouldBe(1u);
        resp[4].ShouldBe((byte)5);

        // Closing window disposes lease and cuts the live socket
        window.Dispose();
        lease.Live.ShouldBeFalse();
        edSigner!.IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task concurrent_non_ssh_window_does_not_block_and_cut_org_revokes_lease()
    {
        var (edPriv, _) = SshKeyGen.GenerateEd25519("concurrent-cut");
        SshSignerKey.TryParse(edPriv, "cc", out var edSigner).ShouldBeTrue();

        await using var harness = await EgressHarness.StartAsync();
        harness.Policies.Policy = new EgressPolicy(OrgOn: true);

        // Concurrent non-SSH window (e.g., background process) open on the same workspace
        using var bgWindow = await harness.OpenAsync();
        using var lease = new SshAgentLease([edSigner!]);
        using var sshWindow = await harness.Windows.OpenAsync(
            EgressHarness.Person,
            EgressHarness.Org,
            EgressHarness.Private,
            static _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([]),
            lease,
            CancellationToken.None);

        using var client = new TcpClient();
        await client.ConnectAsync(harness.Endpoint.Address, harness.Endpoint.Port);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(EgressHarness.Preamble(EgressHarness.Person, lease.VirtualHost, 22)));
        var buf = new byte[64];
        var len = await ReadLineAsync(stream, buf, CancellationToken.None);
        Encoding.ASCII.GetString(buf, 0, len).TrimEnd('\r', '\n').ShouldBe("OK");

        // Send SSH_AGENTC_REQUEST_IDENTITIES (11) -> expect SSH_AGENT_IDENTITIES_ANSWER (12)
        await stream.WriteAsync(new byte[] { 0, 0, 0, 1, 11 });
        var hdr = new byte[4];
        var read = 0;
        while (read < 4)
        {
            var r = await stream.ReadAsync(hdr.AsMemory(read, 4 - read));
            r.ShouldBeGreaterThan(0);
            read += r;
        }
        var respLen = BinaryPrimitives.ReadUInt32BigEndian(hdr);
        respLen.ShouldBeGreaterThan(5u);
        var body = new byte[respLen];
        read = 0;
        while (read < body.Length)
        {
            var r = await stream.ReadAsync(body.AsMemory(read, body.Length - read));
            r.ShouldBeGreaterThan(0);
            read += r;
        }
        body[0].ShouldBe((byte)12);
        BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(1, 4)).ShouldBe(1u);

        // CutOrg immediately disposes the lease and cuts the live socket
        harness.Windows.CutOrg(EgressHarness.Org);
        lease.Live.ShouldBeFalse();
        edSigner!.IsDisposed.ShouldBeTrue();
        var afterCut = await stream.ReadAsync(hdr.AsMemory(0, 1));
        afterCut.ShouldBe(0);
    }

    private static async Task<int> ReadLineAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var i = 0;
        while (i < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(i, 1), ct);
            if (n == 0) break;
            if (buffer[i] == (byte)'\n') return i + 1;
            i++;
        }
        return i;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(
        string fileName, string[] args, string sshAuthSock, string? stdinText = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardInput = stdinText is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["SSH_AUTH_SOCK"] = sshAuthSock;

        using var proc = Process.Start(psi)!;
        if (stdinText is not null)
        {
            await proc.StandardInput.WriteAsync(stdinText);
            proc.StandardInput.Close();
        }
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }
}
