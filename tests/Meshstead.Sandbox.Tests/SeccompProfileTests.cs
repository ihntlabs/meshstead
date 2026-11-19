using System.Diagnostics;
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
    const string UpstreamHash = "886ae167646b7e5db381ecf7c31e6de720a8e8da15cf3202fe1f67f424af2b75";
    const string MachineReviewedHash = "a9e92b1f0be6b9bd4393da908851f23fd3d800cd1a384edc534eb3c359f4e875";

    // What a machine's profile allows on top of the pinned one: the four mount calls a nested container needs.
    static readonly string[] MachineAllowed = ["mount", "pivot_root", "setns", "umount2"];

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

    static JsonObject Machine() => (JsonObject)JsonNode.Parse(SeccompProfile.Machine.Bytes.Span)!;

    static string SeccompFolder() => Path.Combine(PodmanFixture.RepoRoot(), "src", "Meshstead.Sandbox", "Seccomp");

    static byte[] UpstreamBytes() =>
        File.ReadAllBytes(Path.Combine(
            PodmanFixture.RepoRoot(), "src", "Meshstead.Sandbox", "Seccomp", "podman-default.json"));

    static JsonObject Upstream() => (JsonObject)JsonNode.Parse(UpstreamBytes())!;

    static List<JsonObject> Rules(JsonObject profile) =>
        profile["syscalls"]!.AsArray().Select(r => (JsonObject)r!).ToList();

    static string[] NamesOf(JsonObject rule) => rule["names"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

    static string Describe(int number, JsonObject rule) =>
        $"rule {number} ({string.Join(", ", NamesOf(rule).Take(4))}...)";

    static List<int> RuleNumbersNaming(JsonObject profile, string name) =>
        Rules(profile).Select((r, i) => (r, number: i + 1)).Where(x => NamesOf(x.r).Contains(name))
            .Select(x => x.number).ToList();

    // Whole-object comparison. Podman reads `errno` before `errnoRet` and `defaultErrno` before `defaultErrnoRet`, and Go's
    // encoding/json matches keys without regard to case (`"Action"` overrides `"action"`), so reading the exact keys one by
    // one is not enough: any extra or differently spelled key must fail the comparison.
    static void ShouldBeExactly(JsonNode? actual, string expectedJson, string what) =>
        JsonNode.DeepEquals(actual, JsonNode.Parse(expectedJson))
            .ShouldBeTrue($"{what} is not exactly {expectedJson}; it is {actual?.ToJsonString()}");

    [Fact]
    public void the_embedded_profile_is_the_reviewed_one()
    {
        var bytes = SeccompProfile.Embedded.Bytes.ToArray();
        const string message = "The profile changed. This pin is a prompt to review the change, not a value to re-hash. " +
            "Regenerate the file with Seccomp/make-profile.py instead of editing it by hand, and diff the generator's output " +
            "against the committed seccomp.json. Check the rule-by-rule tests in this class: each must still say what the " +
            "profile does. Only then update the hash, in the same PR, and run the network tests " +
            "(MESHSTEAD_TEST_NETWORK=1, see the D0 plan) before it merges.";
        Convert.ToHexStringLower(SHA256.HashData(bytes)).ShouldBe(ReviewedHash, message);
        bytes.Length.ShouldBe(19406, message);
    }

    [Fact]
    public void the_upstream_input_is_the_pinned_file()
    {
        Convert.ToHexStringLower(SHA256.HashData(UpstreamBytes())).ShouldBe(
            UpstreamHash, "podman-default.json must be containers-common v0.66.0's file");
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
        // The key set is pinned: an extra option, or a key spelled in another case, would be read by Podman.
        profile.Select(kv => kv.Key).ShouldBe(["defaultAction", "defaultErrnoRet", "defaultErrno", "archMap", "syscalls"]);
        ShouldBeExactly(profile["defaultAction"], "\"SCMP_ACT_ERRNO\"", "defaultAction");
        ShouldBeExactly(profile["defaultErrnoRet"], "38", "defaultErrnoRet");
        ShouldBeExactly(profile["defaultErrno"], "\"ENOSYS\"", "defaultErrno");

        var upstream = Upstream();
        profile["defaultAction"]!.GetValue<string>().ShouldBe(upstream["defaultAction"]!.GetValue<string>());
        profile["defaultErrnoRet"]!.GetValue<long>().ShouldBe(upstream["defaultErrnoRet"]!.GetValue<long>());
        profile["defaultErrno"]!.GetValue<string>().ShouldBe(upstream["defaultErrno"]!.GetValue<string>());
    }

    [Fact]
    public void the_profile_covers_amd64_and_arm64_only()
    {
        var profile = Profile();
        ShouldBeExactly(profile["archMap"], """
            [{"architecture": "SCMP_ARCH_X86_64", "subArchitectures": ["SCMP_ARCH_X86", "SCMP_ARCH_X32"]},
             {"architecture": "SCMP_ARCH_AARCH64", "subArchitectures": ["SCMP_ARCH_ARM"]}]
            """, "archMap");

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
        ShouldBeExactly(Rules(profile)[31], """
            {"names": ["add_key", "bpf", "fsconfig", "fsmount", "fsopen", "fspick", "keyctl", "mount", "mount_setattr",
                       "move_mount", "open_by_handle_at", "open_tree", "perf_event_open", "pivot_root", "request_key",
                       "setns", "umount", "umount2", "userfaultfd"],
             "action": "SCMP_ACT_ERRNO", "errnoRet": 1, "args": [],
             "comment": "meshstead: refused whatever the capabilities"}
            """, "rule 32");

        foreach (var name in Refused)
            RuleNumbersNaming(profile, name).ShouldBe([32], $"{name} must be named by rule 32 alone");
    }

    [Fact]
    public void clone_and_unshare_are_allowed_only_without_a_new_user_namespace()
    {
        var profile = Profile();
        var rules = Rules(profile);
        // 268435456 is CLONE_NEWUSER (0x10000000). Allowed when the flags have it clear, EPERM when set.
        ShouldBeExactly(rules[32], """
            {"names": ["clone", "unshare"], "action": "SCMP_ACT_ALLOW",
             "args": [{"index": 0, "value": 268435456, "valueTwo": 0, "op": "SCMP_CMP_MASKED_EQ"}],
             "comment": "meshstead: allowed without CLONE_NEWUSER"}
            """, "rule 33");
        ShouldBeExactly(rules[33], """
            {"names": ["clone", "unshare"], "action": "SCMP_ACT_ERRNO", "errnoRet": 1,
             "args": [{"index": 0, "value": 268435456, "valueTwo": 268435456, "op": "SCMP_CMP_MASKED_EQ"}],
             "comment": "meshstead: no new user namespace"}
            """, "rule 34");

        foreach (var name in Filtered)
            RuleNumbersNaming(profile, name).ShouldBe([33, 34], $"{name} must be named by rules 33 and 34 alone");
    }

    [Fact]
    public void clone3_is_not_implemented_so_glibc_falls_back()
    {
        var profile = Profile();
        ShouldBeExactly(Rules(profile)[34], """
            {"names": ["clone3"], "action": "SCMP_ACT_ERRNO", "errnoRet": 38, "args": [],
             "comment": "meshstead: glibc falls back to clone"}
            """, "rule 35");
        RuleNumbersNaming(profile, "clone3").ShouldBe([35]);
    }

    [Fact]
    public void io_uring_calls_fall_to_not_implemented()
    {
        var profile = Profile();
        foreach (var name in new[] { "io_uring_setup", "io_uring_enter", "io_uring_register" })
            RuleNumbersNaming(profile, name).ShouldBeEmpty($"{name} must stay unlisted, so it gets the default answer");
    }

    // ---- a machine's profile (containers inside it) ---------------------------------------------------------------

    [Fact]
    public void the_machine_profile_is_the_reviewed_one()
    {
        var bytes = SeccompProfile.Machine.Bytes.ToArray();
        const string message = "The machine profile changed. As for the pinned profile: regenerate it with " +
            "`make-profile.py --machine`, check every machine row in this class, and run MachineProbeTests and the network " +
            "tests (MESHSTEAD_TEST_NETWORK=1) before updating this hash.";
        Convert.ToHexStringLower(SHA256.HashData(bytes)).ShouldBe(MachineReviewedHash, message);
        bytes.Length.ShouldBe(19079, message);
        SeccompProfile.Machine.FileName.ShouldBe("seccomp-" + MachineReviewedHash[..16] + ".json");
        SeccompProfile.Machine.FileName.ShouldNotBe(SeccompProfile.Embedded.FileName);
    }

    /// <summary>The same document as the pinned profile in every key and every rule but rules 32 to 34.</summary>
    [Fact]
    public void the_machine_profile_is_the_pinned_one_but_for_three_rules()
    {
        var machine = Machine();
        var pinned = Profile();
        machine.Select(kv => kv.Key).ShouldBe(pinned.Select(kv => kv.Key));
        foreach (var key in new[] { "defaultAction", "defaultErrnoRet", "defaultErrno", "archMap" })
            JsonNode.DeepEquals(machine[key], pinned[key]).ShouldBeTrue(key);

        var rules = Rules(machine);
        var pinnedRules = Rules(pinned);
        rules.Count.ShouldBe(35);
        foreach (var i in Enumerable.Range(0, 31).Append(34))
            JsonNode.DeepEquals(rules[i], pinnedRules[i]).ShouldBeTrue($"{Describe(i + 1, rules[i])} differs from the pinned profile");
    }

    [Fact]
    public void the_machine_profile_still_refuses_the_keyring_bpf_and_the_new_mount_api()
    {
        var machine = Machine();
        ShouldBeExactly(Rules(machine)[31], """
            {"names": ["add_key", "bpf", "fsconfig", "fsmount", "fsopen", "fspick", "keyctl", "mount_setattr",
                       "move_mount", "open_by_handle_at", "open_tree", "perf_event_open", "request_key", "umount", "userfaultfd"],
             "action": "SCMP_ACT_ERRNO", "errnoRet": 1, "args": [],
             "comment": "meshstead: refused whatever the capabilities"}
            """, "rule 32");
        foreach (var name in Refused.Except(MachineAllowed))
            RuleNumbersNaming(machine, name).ShouldBe([32], $"{name} must be named by rule 32 alone");
        RuleNumbersNaming(machine, "clone3").ShouldBe([35], "clone3 stays not implemented");
        foreach (var name in new[] { "io_uring_setup", "io_uring_enter", "io_uring_register" })
            RuleNumbersNaming(machine, name).ShouldBeEmpty($"{name} must stay unlisted, so it gets the default answer");
    }

    [Fact]
    public void the_machine_profile_allows_mounts_and_user_namespaces_whatever_the_capabilities()
    {
        var machine = Machine();
        var rules = Rules(machine);
        ShouldBeExactly(rules[32], """
            {"names": ["mount", "pivot_root", "setns", "umount2"], "action": "SCMP_ACT_ALLOW", "args": [],
             "comment": "meshstead machine: mounts in namespaces of its own"}
            """, "rule 33");
        ShouldBeExactly(rules[33], """
            {"names": ["clone", "unshare"], "action": "SCMP_ACT_ALLOW", "args": [],
             "comment": "meshstead machine: user namespaces allowed"}
            """, "rule 34");
        foreach (var name in MachineAllowed)
            RuleNumbersNaming(machine, name).ShouldBe([33], $"{name} must be named by rule 33 alone");
        foreach (var name in Filtered)
            RuleNumbersNaming(machine, name).ShouldBe([34], $"{name} must be named by rule 34 alone");
    }

    /// <summary>Both committed files are the generator's output, and the flag changes nothing of the pinned one.</summary>
    [Theory]
    [InlineData("", "seccomp.json")]
    [InlineData("--machine ", "seccomp-machine.json")]
    public async Task the_generator_makes_the_committed_file(string flag, string file)
    {
        var folder = SeccompFolder();
        var start = new ProcessStartInfo("python3") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-I", "make-profile.py" }.Concat(flag.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Append("podman-default.json"))
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(output);
        var errors = await process.StandardError.ReadToEndAsync();
        await copy;
        await process.WaitForExitAsync();
        process.ExitCode.ShouldBe(0, errors);
        Convert.ToHexStringLower(SHA256.HashData(output.ToArray()))
            .ShouldBe(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, file)))), $"make-profile.py {flag}is not {file}");
    }
}
