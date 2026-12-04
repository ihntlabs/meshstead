using Meshstead.Tools;

namespace Meshstead.Core.Tests;

public class ApprovalKeysTests
{
    [Fact]
    public void danger_keys_are_joined_in_one_order_and_split_back_while_any_other_key_is_never_split()
    {
        ApprovalKeys.Join(["danger:reset-hard", "danger:clean"]).ShouldBe("danger:clean+danger:reset-hard");
        ApprovalKeys.Join(["danger:clean", "danger:reset-hard"]).ShouldBe("danger:clean+danger:reset-hard");
        ApprovalKeys.Parts("danger:clean+danger:reset-hard").ShouldBe(["danger:clean", "danger:reset-hard"]);
        ApprovalKeys.Parts("danger:clean").ShouldBe(["danger:clean"]);
        ApprovalKeys.Parts("danger:settings-file+secret:TOKEN_A").ShouldBe(["danger:settings-file", "secret:TOKEN_A"]);
        ApprovalKeys.Parts("host:a+b.example").ShouldBe(["host:a+b.example"]);
        ApprovalKeys.Parts("danger:clean+host:a.example").ShouldBe(["danger:clean+host:a.example"]);
    }
}
