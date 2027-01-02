using Meshstead.Auth;

namespace Meshstead.Core.Tests.Auth;

public class TotpRecoveryCodesTests
{
    [Fact]
    public void generate_set_creates_ten_unique_crockford_codes_and_salted_hashes()
    {
        var (displayCodes, hashes) = TotpRecoveryCodes.GenerateSet();

        displayCodes.Count.ShouldBe(TotpRecoveryCodes.CodeCount);
        hashes.Count.ShouldBe(TotpRecoveryCodes.CodeCount);
        displayCodes.Distinct(StringComparer.Ordinal).Count().ShouldBe(TotpRecoveryCodes.CodeCount);
        hashes.Select(h => h.SaltBase64).Distinct(StringComparer.Ordinal).Count().ShouldBe(TotpRecoveryCodes.CodeCount);

        foreach (var code in displayCodes)
        {
            code.Length.ShouldBe(11);
            code[5].ShouldBe('-');
            foreach (var c in code.Replace("-", "", StringComparison.Ordinal))
            {
                TotpRecoveryCodes.Alphabet.ShouldContain(c);
                "ILOU".ShouldNotContain(c);
            }
        }

        foreach (var hash in hashes)
        {
            Convert.FromBase64String(hash.SaltBase64).Length.ShouldBe(TotpRecoveryCodes.SaltByteLength);
            Convert.FromBase64String(hash.HashBase64).Length.ShouldBe(TotpRecoveryCodes.HashByteLength);
        }
    }

    [Fact]
    public void try_match_matches_case_and_separator_insensitively()
    {
        var (displayCodes, hashes) = TotpRecoveryCodes.GenerateSet();
        var target = displayCodes[7];
        var formatted = $"  {target[..5].ToLowerInvariant()} {target[6..].ToLowerInvariant()}  ";

        TotpRecoveryCodes.TryMatch(hashes, formatted, out var matchedIndex).ShouldBeTrue();
        matchedIndex.ShouldBe(7);

        var unhyphenated = target.Replace("-", "", StringComparison.Ordinal);
        TotpRecoveryCodes.TryMatch(hashes, unhyphenated, out var idx2).ShouldBeTrue();
        idx2.ShouldBe(7);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123456")]
    [InlineData("00000-0000I")]
    [InlineData("00000-0000L")]
    [InlineData("00000-0000O")]
    [InlineData("00000-0000U")]
    [InlineData("7K4M9-P2W8")]
    [InlineData("7K4M9-P2W8XX")]
    public void try_match_rejects_invalid_shapes_and_non_crockford_chars(string? candidate)
    {
        var (_, hashes) = TotpRecoveryCodes.GenerateSet(2);
        TotpRecoveryCodes.TryMatch(hashes, candidate, out var matchedIndex).ShouldBeFalse();
        matchedIndex.ShouldBe(-1);
        TotpRecoveryCodes.IsRecoveryCodeShape(candidate).ShouldBeFalse();
    }

    [Fact]
    public void try_match_returns_false_for_wrong_code_or_empty_store()
    {
        var (displayCodes, hashes) = TotpRecoveryCodes.GenerateSet(2);
        var other = displayCodes[0] == "00000-00000" ? "11111-11111" : "00000-00000";

        TotpRecoveryCodes.TryMatch(hashes, other, out var idx1).ShouldBeFalse();
        idx1.ShouldBe(-1);

        TotpRecoveryCodes.TryMatch(null, displayCodes[0], out var idx2).ShouldBeFalse();
        idx2.ShouldBe(-1);

        TotpRecoveryCodes.TryMatch([], displayCodes[0], out var idx3).ShouldBeFalse();
        idx3.ShouldBe(-1);
    }

    [Fact]
    public void try_match_tolerates_null_and_corrupt_entries_without_throwing()
    {
        var (displayCodes, validHashes) = TotpRecoveryCodes.GenerateSet(1);
        var stored = new List<TotpRecoveryCodeHash>
        {
            null!,
            new() { SaltBase64 = "!!!not-base64!!!", HashBase64 = "also-bad" },
            new() { SaltBase64 = Convert.ToBase64String(new byte[8]), HashBase64 = validHashes[0].HashBase64 },
            new() { SaltBase64 = validHashes[0].SaltBase64, HashBase64 = Convert.ToBase64String(new byte[16]) },
            validHashes[0],
        };

        TotpRecoveryCodes.TryMatch(stored, displayCodes[0], out var matchedIndex).ShouldBeTrue();
        matchedIndex.ShouldBe(4);
    }
}
