using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Meshstead.Sandbox.Tests;

/// <summary>
/// The embedded seccomp profile, checked against Podman's default rule by rule. No Podman is needed: these read the
/// embedded bytes and the committed upstream input. Rule numbers are 1-based, in file order.
/// </summary>
public class SeccompProfileTests
{
    // Every literal below is written out here on purpose: none is read back from the code or the generator under test.
    const string ReviewedHash = "18d90acc2c03d41c0c4f85573f4c86e5da5011d420547ef2c426e819a8080376";
    const long CloneNewUser = 0x10000000; // 268435456

    static readonly string[] Refused =
    [
        "setns", "bpf", "userfaultfd", "keyctl", "add_key", "request_key", "perf_event_open",
        "mount", "umount", "umount2", "fsopen", "fsconfig", "fsmount", "fspick", "open_tree",
        "move_mount", "mount_setattr", "pivot_root", "open_by_handle_at",
    ];

    static readonly string[] Filtered = ["clone", "unshare"];

    // The 22 names that move out of Podman's rules: the 19 refused, clone and unshare, and clone3.
    static readonly string[] Moved = [.. Refused, "clone", "unshare", "clone3"];

    static readonly string[] KeptArches = ["amd64", "x32", "x86", "arm", "arm64"];

    static JsonObject Profile() => (JsonObject)JsonNode.Parse(SeccompProfile.Embedded.Bytes.Span)!;

    static JsonObject Upstream() =>
        (JsonObject)JsonNode.Parse(File.ReadAllBytes(Path.Combine(
            PodmanFixture.RepoRoot(), "src", "Meshstead.Sandbox", "Seccomp", "podman-default.json")))!;

    static List<JsonObject> Rules(JsonObject profile) =>
        profile["syscalls"]!.AsArray().Select(r => (JsonObject)r!).ToList();

    static string[] NamesOf(JsonObject rule) => rule["names"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

    static string Describe(int number, JsonObject rule) =>
        $"rule {number} ({string.Join(", ", NamesOf(rule).Take(4))}...)";

    static List<int> RuleNumbersNaming(JsonObject profile, string name) =>
        Rules(profile).Select((r, i) => (r, number: i + 1)).Where(x => NamesOf(x.r).Contains(name))
            .Select(x => x.number).ToList();

    static void ShouldHaveNoScope(JsonObject rule, int number)
    {
        rule.ContainsKey("includes").ShouldBeFalse($"rule {number} must have no includes");
        rule.ContainsKey("excludes").ShouldBeFalse($"rule {number} must have no excludes");
    }

    [Fact]
    public void the_embedded_profile_is_the_reviewed_one()
    {
        var bytes = SeccompProfile.Embedded.Bytes.ToArray();
        const string message = "The profile changed. Update this hash in the same PR, and run the network tests " +
            "(MESHSTEAD_TEST_NETWORK=1, see the D0 plan) before it merges.";
        Convert.ToHexStringLower(SHA256.HashData(bytes)).ShouldBe(ReviewedHash, message);
        bytes.Length.ShouldBe(19406, message);
    }

    [Fact]
    public void the_file_name_is_the_hash_of_the_bytes()
    {
        var bytes = SeccompProfile.Embedded.Bytes.ToArray();
        SeccompProfile.Embedded.FileName.ShouldBe(
            "seccomp-" + Convert.ToHexStringLower(SHA256.HashData(bytes))[..16] + ".json");

        var changed = (byte[])bytes.Clone();
        changed[0] ^= 1;
        SeccompProfile.FileNameOf(changed).ShouldNotBe(SeccompProfile.Embedded.FileName);

        // Control: the same bytes, in a copy, give the same name.
        SeccompProfile.FileNameOf((byte[])bytes.Clone()).ShouldBe(SeccompProfile.Embedded.FileName);
    }

    [Fact]
    public void the_default_answer_is_not_implemented()
    {
        var profile = Profile();
        profile["defaultAction"]!.GetValue<string>().ShouldBe("SCMP_ACT_ERRNO");
        profile["defaultErrnoRet"]!.GetValue<long>().ShouldBe(38);

        var upstream = Upstream();
        profile["defaultAction"]!.GetValue<string>().ShouldBe(upstream["defaultAction"]!.GetValue<string>());
        profile["defaultErrnoRet"]!.GetValue<long>().ShouldBe(upstream["defaultErrnoRet"]!.GetValue<long>());
    }

    [Fact]
    public void the_profile_covers_amd64_and_arm64_only()
    {
        var profile = Profile();
        var arches = profile["archMap"]!.AsArray().Select(a => (JsonObject)a!).ToList();
        arches.Count.ShouldBe(2);
        arches[0]["architecture"]!.GetValue<string>().ShouldBe("SCMP_ARCH_X86_64");
        arches[0]["subArchitectures"]!.AsArray().Select(s => s!.GetValue<string>())
            .ShouldBe(["SCMP_ARCH_X86", "SCMP_ARCH_X32"], ignoreOrder: true);
        arches[1]["architecture"]!.GetValue<string>().ShouldBe("SCMP_ARCH_AARCH64");
        arches[1]["subArchitectures"]!.AsArray().Select(s => s!.GetValue<string>())
            .ShouldBe(["SCMP_ARCH_ARM"], ignoreOrder: true);

        var rules = Rules(profile);
        for (var i = 0; i < rules.Count; i++)
        {
            var only = rules[i]["includes"]?["arches"]?.AsArray().Select(a => a!.GetValue<string>()).ToArray();
            if (only is { Length: > 0 })
                only.Intersect(KeptArches).ShouldNotBeEmpty(
                    $"{Describe(i + 1, rules[i])} applies only to {string.Join(" ", only)}");
        }
    }

    [Fact]
    public void every_podman_rule_is_kept_but_for_the_moved_names()
    {
        var expected = new List<JsonObject>();
        foreach (var rule in Rules(Upstream()))
        {
            var only = rule["includes"]?["arches"]?.AsArray().Select(a => a!.GetValue<string>()).ToArray();
            if (only is { Length: > 0 } && !only.Intersect(KeptArches).Any()) continue;
            var names = NamesOf(rule).Where(n => !Moved.Contains(n)).ToArray();
            if (names.Length == 0) continue;
            var copy = (JsonObject)rule.DeepClone();
            copy["names"] = new JsonArray(names.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
            expected.Add(copy);
        }

        expected.Count.ShouldBe(31);
        var actual = Rules(Profile());
        actual.Count.ShouldBe(35);
        for (var i = 0; i < expected.Count; i++)
            JsonNode.DeepEquals(expected[i], actual[i])
                .ShouldBeTrue($"{Describe(i + 1, expected[i])} differs from Podman's default");
    }

    [Fact]
    public void the_profile_refuses_exactly_these_calls()
    {
        var profile = Profile();
        var rules = Rules(profile);
        var rule = rules[31];
        rule["action"]!.GetValue<string>().ShouldBe("SCMP_ACT_ERRNO");
        rule["errnoRet"]!.GetValue<long>().ShouldBe(1);
        NamesOf(rule).ShouldBe(Refused, ignoreOrder: true);
        NamesOf(rule).Length.ShouldBe(19);
        rule["args"]!.AsArray().Count.ShouldBe(0);
        ShouldHaveNoScope(rule, 32);

        foreach (var name in Refused)
            RuleNumbersNaming(profile, name).ShouldBe([32], $"{name} must be named by rule 32 alone");
    }

    [Fact]
    public void clone_and_unshare_are_allowed_only_without_a_new_user_namespace()
    {
        var profile = Profile();
        var rules = Rules(profile);

        var allow = rules[32];
        allow["action"]!.GetValue<string>().ShouldBe("SCMP_ACT_ALLOW");
        NamesOf(allow).ShouldBe(Filtered, ignoreOrder: true);
        ShouldHaveNoScope(allow, 33);
        var allowArgs = allow["args"]!.AsArray();
        allowArgs.Count.ShouldBe(1);
        allowArgs[0]!["index"]!.GetValue<long>().ShouldBe(0);
        allowArgs[0]!["value"]!.GetValue<long>().ShouldBe(268435456);
        allowArgs[0]!["valueTwo"]!.GetValue<long>().ShouldBe(0);
        allowArgs[0]!["op"]!.GetValue<string>().ShouldBe("SCMP_CMP_MASKED_EQ");

        var deny = rules[33];
        deny["action"]!.GetValue<string>().ShouldBe("SCMP_ACT_ERRNO");
        deny["errnoRet"]!.GetValue<long>().ShouldBe(1);
        NamesOf(deny).ShouldBe(Filtered, ignoreOrder: true);
        ShouldHaveNoScope(deny, 34);
        var denyArgs = deny["args"]!.AsArray();
        denyArgs.Count.ShouldBe(1);
        denyArgs[0]!["index"]!.GetValue<long>().ShouldBe(0);
        denyArgs[0]!["value"]!.GetValue<long>().ShouldBe(268435456);
        denyArgs[0]!["valueTwo"]!.GetValue<long>().ShouldBe(268435456);
        denyArgs[0]!["op"]!.GetValue<string>().ShouldBe("SCMP_CMP_MASKED_EQ");

        foreach (var name in Filtered)
            RuleNumbersNaming(profile, name).ShouldBe([33, 34], $"{name} must be named by rules 33 and 34 alone");
        (268435456L).ShouldBe(CloneNewUser);
    }

    [Fact]
    public void clone3_is_not_implemented_so_glibc_falls_back()
    {
        var profile = Profile();
        var rule = Rules(profile)[34];
        NamesOf(rule).ShouldBe(["clone3"]);
        rule["action"]!.GetValue<string>().ShouldBe("SCMP_ACT_ERRNO");
        rule["errnoRet"]!.GetValue<long>().ShouldBe(38);
        RuleNumbersNaming(profile, "clone3").ShouldBe([35]);
    }

    [Fact]
    public void io_uring_calls_fall_to_not_implemented()
    {
        var profile = Profile();
        foreach (var name in new[] { "io_uring_setup", "io_uring_enter", "io_uring_register" })
            RuleNumbersNaming(profile, name).ShouldBeEmpty($"{name} must stay unlisted, so it gets the default answer");
    }
}
