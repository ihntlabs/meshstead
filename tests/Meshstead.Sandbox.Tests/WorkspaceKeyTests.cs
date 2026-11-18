using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests;

public class WorkspaceKeyTests
{
    [Fact]
    public void keys_round_trip()
    {
        var g = Guid.NewGuid();
        WorkspaceKey.IsValid(WorkspaceKey.ForPerson(g, "jules")).ShouldBeTrue();
        WorkspaceKey.IsValid(WorkspaceKey.ForRoom(g)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("p-")]
    [InlineData("r-0123456789abcdef0123456789abcde")] // "r-" + 31 hex
    [InlineData("r-0123456789abcdef0123456789abcdef/x")] // "r-" + 32 hex + "/x"
    [InlineData("r-0123456789abcdef0123456789abcdef\n")] // "r-" + 32 hex + "\n"
    [InlineData("r-0123456789abcdef0123456789abcdef-ckpt")] // "r-" + 32 hex + "-ckpt"
    [InlineData("ckpt-r-0123456789abcdef0123456789abcdef")] // "ckpt-r-" + 32 hex
    [InlineData("p-0123456789abcdef0123456789abcdef-Jules")] // "p-" + 32 hex + "-Jules"
    [InlineData("p-0123456789abcdef0123456789abcdef-a")] // "p-" + 32 hex + "-a"
    [InlineData("x-0123456789abcdef0123456789abcdef")] // "x-" + 32 hex
    [InlineData("r-0123456789ABCDEF0123456789ABCDEF")] // "r-" + 32 uppercase hex
    [InlineData("../r-0123456789abcdef0123456789abcdef")] // "../r-" + 32 hex
    public void anything_else_is_not_a_key(string? key)
    {
        WorkspaceKey.IsValid(key).ShouldBeFalse();
    }

    /// <summary>A name that is not a key gets the strictest profile, and its commands are ended as 10001, never as root.</summary>
    [Theory]
    [InlineData("x")]
    [InlineData("P-0123456789abcdef0123456789abcdef-agent")] // "P-" + 32 hex + "-agent"
    [InlineData("p-0123456789abcdef0123456789abcdef-agent\n")] // "p-" + 32 hex + "-agent\n"
    [InlineData("r-0123456789abcdef0123456789abcde")] // "r-" + 31 hex
    public void anything_else_gets_the_sealed_profile(string key)
    {
        SealFlags.ProfileOf(key).ShouldBe(SealProfile.Sealed);
        SealFlags.KillerUser(key).ShouldBe("10001:10001");
        // Control: the same shapes, written right, are a private and a shared key.
        SealFlags.ProfileOf("p-0123456789abcdef0123456789abcdef-agent").ShouldBe(SealProfile.Private);
        SealFlags.ProfileOf("r-0123456789abcdef0123456789abcdef").ShouldBe(SealProfile.Shared);
    }
}
