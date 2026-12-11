using System.IO.Compression;
using System.Text;
using Meshstead.Rooms;
using Meshstead.Tools.Git;
using Meshstead.Tools;
using Shouldly;

namespace Meshstead.Core.Tests.Git;

public class UnattendedGitGuardTests
{
    private static byte[] PktLine(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var len = payload.Length + 4;
        var header = Encoding.ASCII.GetBytes(len.ToString("x4"));
        return [.. header, .. payload];
    }

    private static byte[] FlushPkt() => Encoding.ASCII.GetBytes("0000");

    private static byte[] Chunked(params byte[][] chunks)
    {
        using var ms = new MemoryStream();
        foreach (var c in chunks)
        {
            ms.Write(Encoding.ASCII.GetBytes(c.Length.ToString("x") + "\r\n"));
            ms.Write(c);
            ms.Write(Encoding.ASCII.GetBytes("\r\n"));
        }
        ms.Write(Encoding.ASCII.GetBytes("0\r\n\r\n"));
        return ms.ToArray();
    }

    private static byte[] Gzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(raw);
        return ms.ToArray();
    }

    [Fact]
    public async Task receive_pack_inspector_enforces_allowlist_deletions_caps_and_replays_raw_bytes()
    {
        var oldOid = new string('a', 40);
        var newOid = new string('b', 40);
        var zeroOid40 = new string('0', 40);
        var zeroOid64 = new string('0', 64);

        // 1. 0000 probe allowed
        var probeBytes = FlushPkt();
        var probeHead = new GitRequestHead("POST", "http://github.com/o/r.git/git-receive-pack", "HTTP/1.1",
            [new("Content-Length", probeBytes.Length.ToString())], probeBytes);
        var probe = await UnattendedGitGuard.InspectReceivePackHeaderAsync(probeHead, Stream.Null, CancellationToken.None);
        probe.Allowed.ShouldBeTrue();
        probe.TargetBranches.ShouldBeEmpty();

        // 2. Feature branch push allowed & exact raw bytes captured (with chunked + gzip)
        var featPkt = (byte[])[.. PktLine($"{oldOid} {newOid} refs/heads/feat/wave3\0report-status\n"), .. FlushPkt(), .. Encoding.ASCII.GetBytes("PACK_DATA")];
        var gzChunked = Chunked(Gzip(featPkt));
        var featHead = new GitRequestHead("POST", "http://github.com/o/r.git/git-receive-pack", "HTTP/1.1",
            [new("Transfer-Encoding", "chunked"), new("Content-Encoding", "gzip")], gzChunked.AsMemory(0, 10));
        await using var tailStream = new MemoryStream(gzChunked, 10, gzChunked.Length - 10);
        var feat = await UnattendedGitGuard.InspectReceivePackHeaderAsync(featHead, tailStream, CancellationToken.None);
        feat.Allowed.ShouldBeTrue(feat.Reason);
        feat.TargetBranches.ShouldBe(["feat/wave3"]);
        // Buffered + remaining tailStream equals exact original wire bytes
        var remainingTail = new byte[tailStream.Length - tailStream.Position];
        _ = await tailStream.ReadAsync(remainingTail);
        byte[] replayed = [.. feat.BufferedRawBytes, .. remainingTail];
        replayed.ShouldBe(gzChunked);

        // 3. Protected branches, tags, PR refs, deletions, push-cert, dual framing all blocked
        var blockedPayloads = new[]
        {
            (byte[])[.. PktLine($"{oldOid} {newOid} refs/heads/main\n"), .. FlushPkt()],
            (byte[])[.. PktLine($"{oldOid} {newOid} refs/heads/release/1.0\n"), .. FlushPkt()],
            (byte[])[.. PktLine($"{oldOid} {newOid} refs/tags/v1.0.0\n"), .. FlushPkt()],
            (byte[])[.. PktLine($"{oldOid} {newOid} refs/pull/12/head\n"), .. FlushPkt()],
            (byte[])[.. PktLine($"{oldOid} {zeroOid40} refs/heads/feat/x\n"), .. FlushPkt()],
            (byte[])[.. PktLine($"{new string('a', 64)} {zeroOid64} refs/heads/feat/x\n"), .. FlushPkt()],
            (byte[])[.. PktLine($"{oldOid} {newOid} refs/heads/feat/x\0push-cert=nonce\n"), .. FlushPkt()],
            // Multiple commands: 1 safe + 1 protected => blocked!
            (byte[])[.. PktLine($"{oldOid} {newOid} refs/heads/feat/ok\n"), .. PktLine($"{oldOid} {newOid} refs/heads/master\n"), .. FlushPkt()],
        };

        foreach (var body in blockedPayloads)
        {
            var head = new GitRequestHead("POST", "http://github.com/o/r.git/git-receive-pack", "HTTP/1.1",
                [new("Content-Length", body.Length.ToString())], body);
            var res = await UnattendedGitGuard.InspectReceivePackHeaderAsync(head, Stream.Null, CancellationToken.None);
            res.Allowed.ShouldBeFalse();
        }

        // Dual Transfer-Encoding + Content-Length rejected (smuggling guard)
        var dualHead = new GitRequestHead("POST", "http://github.com/o/r.git/git-receive-pack", "HTTP/1.1",
            [new("Content-Length", "4"), new("Transfer-Encoding", "chunked")], probeBytes);
        (await UnattendedGitGuard.InspectReceivePackHeaderAsync(dualHead, Stream.Null, CancellationToken.None)).Allowed.ShouldBeFalse();
    }

    [Fact]
    public void graphql_inspector_allows_read_queries_and_blocks_mutations_escapes_and_smuggling()
    {
        // Allowed read-only queries (including comments & string literals containing "mutation")
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"query { viewer { login } }"}""")).ShouldBeTrue();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"{ viewer { login } }"}""")).ShouldBeTrue();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"# mutation test\nquery Q($x: String = \"mutation\") { viewer { login } }"}""")).ShouldBeTrue();

        // Blocked mutations, subscriptions, unicode escapes, arrays, duplicate query keys, non-identity encoding, _json, surrogate, query strings
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"mutation { mergePullRequest(input:{}) { clientMutationId } }"}""")).ShouldBeFalse();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"subscription { onEvent { id } }"}""")).ShouldBeFalse();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"\u006dutation { mergePullRequest(input:{}) { clientMutationId } }"}""")).ShouldBeFalse();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""[{"query":"{ viewer { login } }"}]""")).ShouldBeFalse();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"{ a }","query":"mutation { b }"}""")).ShouldBeFalse();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"{ a }"}"""), "gzip").ShouldBeFalse();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"{ a }","_json":[{"query":"mutation { b }"}]}""")).ShouldBeFalse();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"\ud800"}""")).ShouldBeFalse();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"{ a }"}"""), null, new Uri("https://api.github.com/graphql?query=mutation{b}")).ShouldBeFalse();
        UnattendedGitGuard.IsReadOnlyGraphQlRequest(Encoding.UTF8.GetBytes("""{"query":"query($x: Input = { a: 1 }) { viewer { login } }"}""")).ShouldBeTrue();
    }

    [Fact]
    public async Task initiators_hardline_keys_and_shell_checks_fail_closed()
    {
        var p = new PersonId(Guid.NewGuid());
        Initiators.IsUnattended([Initiators.Person(p)]).ShouldBeFalse();
        Initiators.IsUnattended(null).ShouldBeTrue();
        Initiators.IsUnattended([]).ShouldBeTrue();
        Initiators.IsUnattended([Initiators.Job(Guid.NewGuid())]).ShouldBeTrue();
        Initiators.IsUnattended([Initiators.BoardCard(Guid.NewGuid())]).ShouldBeTrue();
        Initiators.IsUnattended([Initiators.Subagent(Guid.NewGuid()), Initiators.Person(p)]).ShouldBeTrue();

        ApprovalAuthority.YoloHardlineKeys.ShouldContain("danger:force-push");
        ApprovalAuthority.YoloHardlineKeys.ShouldContain("danger:delete-remote");
        ApprovalAuthority.YoloHardlineKeys.ShouldContain("danger:gh-delete-repo");
        ApprovalAuthority.YoloHardlineKeys.ShouldContain("danger:gh-public");

        DangerousCommands.CheckUnattendedCodeShip("git push origin main").ShouldNotBeEmpty();
        DangerousCommands.CheckUnattendedCodeShip("git push origin dev").ShouldNotBeEmpty();
        DangerousCommands.CheckUnattendedCodeShip("git push --force origin feat/x").ShouldNotBeEmpty();
        DangerousCommands.CheckUnattendedCodeShip("gh pr merge 12 --squash").ShouldNotBeEmpty();
        DangerousCommands.CheckUnattendedCodeShip("gh release create v1.0").ShouldNotBeEmpty();
        DangerousCommands.CheckUnattendedCodeShip("git push -u origin feat/safe-branch").ShouldBeEmpty();
        DangerousCommands.CheckUnattendedCodeShip("git push -u origin feat/main").ShouldBeEmpty();
        DangerousCommands.CheckUnattendedCodeShip("gh api -X POST repos/o/r/pulls").ShouldBeEmpty();
        DangerousCommands.CheckUnattendedCodeShip("gh pr view 12").ShouldBeEmpty();

        // Protected branches + calibrated API write allowlist + AllowHexSpecifier pkt-line check
        UnattendedGitGuard.IsProtectedBranchName("dev").ShouldBeTrue();
        UnattendedGitGuard.IsProtectedBranchName("staging").ShouldBeTrue();
        UnattendedGitGuard.IsProtectedBranchName("stable").ShouldBeTrue();
        UnattendedGitGuard.IsProtectedBranchName("release-1.0").ShouldBeTrue();
        UnattendedGitGuard.IsProtectedBranchName("feat/main").ShouldBeFalse();

        UnattendedGitGuard.IsAllowedUnattendedApiWrite("POST", new Uri("https://api.github.com/repos/o/r/pulls")).ShouldBeTrue();
        UnattendedGitGuard.IsAllowedUnattendedApiWrite("POST", new Uri("https://api.github.com/repos/o/r/issues/1/comments")).ShouldBeTrue();
        UnattendedGitGuard.IsAllowedUnattendedApiWrite("POST", new Uri("https://api.github.com/repos/o/r/issues/1/labels")).ShouldBeTrue();
        UnattendedGitGuard.IsAllowedUnattendedApiWrite("PUT", new Uri("https://api.github.com/repos/o/r/pulls/1/merge")).ShouldBeFalse();
        UnattendedGitGuard.IsAllowedUnattendedApiWrite("POST", new Uri("https://api.github.com/repos/o/r/releases")).ShouldBeFalse();
        UnattendedGitGuard.IsAllowedUnattendedApiWrite("PUT", new Uri("https://api.github.com/repos/o/r/contents/README.md")).ShouldBeFalse();

        var spaceHex = Encoding.ASCII.GetBytes("   0");
        var spaceHead = new GitRequestHead("POST", "http://github.com/o/r.git/git-receive-pack", "HTTP/1.1",
            [new("Content-Length", spaceHex.Length.ToString())], spaceHex);
        (await UnattendedGitGuard.InspectReceivePackHeaderAsync(spaceHead, Stream.Null, CancellationToken.None)).Allowed.ShouldBeFalse();
    }

    [Fact]
    public async Task receive_pack_allows_large_gzipped_packfile_on_feature_branch_and_blocks_gzip_bomb_before_flush()
    {
        // Feature-branch push followed by >128 KiB of compressible PACK data after 0000: must succeed
        var cmd = $"{new string('0', 40)} {new string('a', 40)} refs/heads/feat/large-pack\0report-status\n";
        var pkt = $"{cmd.Length + 4:x4}{cmd}0000";
        var rawFeature = Encoding.ASCII.GetBytes(pkt).Concat(new byte[140 * 1024]).ToArray();
        var gzFeature = Gzip(rawFeature);
        var headFeature = new GitRequestHead("POST", "/org/repo.git/git-receive-pack", "HTTP/1.1",
            [new("Content-Length", gzFeature.Length.ToString()), new("Content-Encoding", "gzip")], ReadOnlyMemory<byte>.Empty);
        using (var ms = new MemoryStream(gzFeature))
        {
            var verdict = await UnattendedGitGuard.InspectReceivePackHeaderAsync(headFeature, ms, CancellationToken.None);
            verdict.Allowed.ShouldBeTrue();
            verdict.TargetBranches.ShouldBe(["feat/large-pack"]);
        }

        // Gzip bomb (>128 KiB of uncompressed command bytes before 0000): must be blocked
        var bombBody = new byte[140 * 1024];
        Encoding.ASCII.GetBytes("ffff").CopyTo(bombBody, 0);
        Array.Fill(bombBody, (byte)'a', 4, bombBody.Length - 4);
        var gzBomb = Gzip(bombBody);
        var headBomb = new GitRequestHead("POST", "/org/repo.git/git-receive-pack", "HTTP/1.1",
            [new("Content-Length", gzBomb.Length.ToString()), new("Content-Encoding", "gzip")], ReadOnlyMemory<byte>.Empty);
        using (var ms = new MemoryStream(gzBomb))
        {
            var verdict = await UnattendedGitGuard.InspectReceivePackHeaderAsync(headBomb, ms, CancellationToken.None);
            verdict.Allowed.ShouldBeFalse();
        }
    }
}
