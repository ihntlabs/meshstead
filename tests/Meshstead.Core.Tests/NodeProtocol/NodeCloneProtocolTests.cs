using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meshstead.Node;
using Meshstead.NodeProtocol;

namespace Meshstead.Core.Tests.NodeProtocolTests;

public sealed class NodeCloneProtocolTests
{
    [Fact]
    public void NodeClonePaths_AreDeterministic_AndNeverLeakHostPaths()
    {
        var slug1 = NodeClonePaths.BuildCloneSlug("my-repo", "p-1234-codex");
        var slug2 = NodeClonePaths.BuildCloneSlug("MY-REPO", "p-1234-codex");
        var slugOther = NodeClonePaths.BuildCloneSlug("other-repo", "p-1234-codex");

        slug1.ShouldBe(slug2);
        slug1.ShouldNotBe(slugOther);
        slug1.ShouldNotContain("/");
        slug1.ShouldNotContain("\\");
        slug1.ShouldNotContain("..");

        var branch = NodeClonePaths.BuildBranchName("feat/my-branch", "p-1234-codex");
        branch.ShouldBe("feat/my-branch");

        var fallbackBranch = NodeClonePaths.BuildBranchName(null, "p-1234-codex");
        fallbackBranch.ShouldStartWith("meshstead/ws-");

        var display = NodeClonePaths.BuildRelativeDisplayPath(slug1);
        display.ShouldBe($"~/.local/share/meshstead-node/clones/{slug1}");

        var fetch = NodeClonePaths.BuildFetchCommand(slug1, branch);
        fetch.ShouldBe($"git fetch ~/.local/share/meshstead-node/clones/{slug1} feat/my-branch");

        var resolved = NodeClonePaths.ResolveClonesRootPath("/home/alice");
        resolved.ShouldBe(Path.Combine("/home/alice", ".local", "share", "meshstead-node", "clones"));
    }

    [Fact]
    public void NodeClonePaths_SanitizesUnsafeBranchAndSlugInputs()
    {
        var slug = NodeClonePaths.BuildCloneSlug("../../etc", "key/with spaces");
        slug.ShouldNotContain("/");
        slug.ShouldNotContain("\\");
        slug.ShouldNotContain("..");
        slug.ShouldNotContain(" ");

        var branch = NodeClonePaths.BuildBranchName("  ../../bad..branch.lock  ", "ws-1");
        branch.ShouldStartWith("meshstead/ws-");

        var display = NodeClonePaths.BuildRelativeDisplayPath("../evil/slug");
        display.ShouldBe("~/.local/share/meshstead-node/clones/evilslug");
    }

    [Fact]
    public void CloneDtosAndEnum_RoundTripThroughSourceGenJsonContext()
    {
        var ctx = NodeProtocolJsonContext.Default;
        RoundTrip(WsTargetMode.Clone, ctx.WsTargetMode);
        RoundTrip(new WsCloneRemoveArgs("p-1-a", "demo"), ctx.WsCloneRemoveArgs);
        RoundTrip(new WsCloneRemoveReply(true), ctx.WsCloneRemoveReply);

        NodeWorkspaceToolNames.All.ShouldContain(NodeWorkspaceToolNames.CloneRemove);
        NodeWorkspaceToolNames.IsWorkspaceTool(NodeWorkspaceToolNames.CloneRemove).ShouldBeTrue();
        NodeWorkspaceToolNames.CloneRemove.ShouldBe("ws_clone_remove");
        ((int)WsTargetMode.Clone).ShouldBe(2);
    }

    [Fact]
    public void LegacyJsonWithoutCloneFields_DeserializesWithSafeDefaults()
    {
        var ctx = NodeProtocolJsonContext.Default;

        var policyCfg = JsonSerializer.Deserialize("""{"profile":"Personal"}""", ctx.NodePolicyConfig)!;
        policyCfg.AllowGitClones.ShouldBeTrue();
        policyCfg.CloneOnly.ShouldBeFalse();

        var posture = JsonSerializer.Deserialize("""{"files":"Off","shell":"Off","allowedRootCount":0}""", ctx.NodePosture)!;
        posture.AllowGitClones.ShouldBeTrue();
        posture.CloneOnly.ShouldBeFalse();

        var hello = JsonSerializer.Deserialize(
            """{"protocolVersion":1,"clientVersion":"0.4.0","os":"Linux","arch":"X64","hostname":"dev","posture":{"files":"Off","shell":"Off","allowedRootCount":0},"capabilities":[]}""",
            ctx.NodeHello)!;
        hello.AllowGitClones.ShouldBeTrue();
        hello.CloneOnly.ShouldBeFalse();
    }

    [Fact]
    public void LanBridge_ForcesAllowGitClonesAndCloneOnlyToFalse()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), "meshstead-lan-clone-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var policy = NodePolicy.Create(new NodePolicyConfig
            {
                Profile = NodeDeviceProfile.LanBridge,
                AllowGitClones = true,
                CloneOnly = true,
                AllowGitWorktrees = true,
            }, tempHome, Path.Combine(tempHome, ".config", "meshstead-node"));

            policy.AllowGitClones.ShouldBeFalse();
            policy.CloneOnly.ShouldBeFalse();
            policy.AllowGitWorktrees.ShouldBeFalse();

            var posture = policy.ToPosture();
            posture.AllowGitClones.ShouldBeFalse();
            posture.CloneOnly.ShouldBeFalse();
        }
        finally
        {
            try { if (Directory.Exists(tempHome)) Directory.Delete(tempHome, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData(" True ", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Program_IsTruthyEnv_ParsesCloneOnlyFlag(string? raw, bool expected)
    {
        Program.IsTruthyEnv(raw).ShouldBe(expected);
    }

    private static void RoundTrip<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        var restored = JsonSerializer.Deserialize(json, typeInfo);
        var reserialized = JsonSerializer.Serialize(restored!, typeInfo);
        reserialized.ShouldBe(json);
    }
}
