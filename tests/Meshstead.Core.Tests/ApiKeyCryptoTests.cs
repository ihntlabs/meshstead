using Meshstead.ApiKeys;

namespace Meshstead.Core.Tests;

public class ApiKeyCryptoTests
{
    [Fact]
    public void generate_produces_prefixed_key_and_matching_sha256_hash()
    {
        var (rawKey, prefix, hash) = ApiKeyCrypto.Generate();

        rawKey.ShouldStartWith(ApiKeyCrypto.Prefix);
        rawKey.Length.ShouldBeGreaterThan(ApiKeyCrypto.Prefix.Length + 20);
        prefix.ShouldStartWith(ApiKeyCrypto.Prefix);
        rawKey.ShouldStartWith(prefix);
        hash.Length.ShouldBe(64);
        hash.ShouldBe(ApiKeyCrypto.Hash(rawKey));
        ApiKeyCrypto.LooksLikeApiKey(rawKey).ShouldBeTrue();
        ApiKeyCrypto.Verify(rawKey, hash).ShouldBeTrue();
    }

    [Fact]
    public void generate_produces_distinct_keys_each_call()
    {
        var (k1, _, h1) = ApiKeyCrypto.Generate();
        var (k2, _, h2) = ApiKeyCrypto.Generate();

        k1.ShouldNotBe(k2);
        h1.ShouldNotBe(h2);
    }

    [Fact]
    public void verify_rejects_wrong_key_or_malformed_hash()
    {
        var (rawKey, _, hash) = ApiKeyCrypto.Generate();
        var (otherKey, _, _) = ApiKeyCrypto.Generate();

        ApiKeyCrypto.Verify(otherKey, hash).ShouldBeFalse();
        ApiKeyCrypto.Verify(rawKey, "not-a-valid-hash").ShouldBeFalse();
        ApiKeyCrypto.Verify("", hash).ShouldBeFalse();
        ApiKeyCrypto.Verify(rawKey, "").ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("sk_123456", false)]
    [InlineData("msk_", false)]
    [InlineData("msk_abc", true)]
    public void looks_like_api_key_checks_prefix(string? token, bool expected)
    {
        ApiKeyCrypto.LooksLikeApiKey(token).ShouldBe(expected);
    }
}
