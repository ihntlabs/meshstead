using Meshstead.Connections;
using Meshstead.Secrets;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Core.Tests.Secrets;

public class EphemeralSecretRefresherTests
{
    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    [Fact]
    public async Task skips_refresh_when_more_than_60_seconds_remain_and_refreshes_at_boundary()
    {
        var start = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var refresher = new EphemeralSecretRefresher(clock);
        var refreshCalls = 0;

        var seed = new EphemeralSecretValue("initial-token-secret", start.AddSeconds(61));
        var first = await refresher.GetOrRefreshAsync(
            "conn:1",
            seed,
            _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(EphemeralSecretResult.Ok("refreshed-token-secret", clock.GetUtcNow().AddHours(1)));
            },
            CancellationToken.None);

        first.Succeeded.ShouldBeTrue();
        first.Secret!.Value.ShouldBe("initial-token-secret");
        refreshCalls.ShouldBe(0);

        // Advance 1s so exactly 60s remain (<= RefreshSkew): must refresh on demand.
        clock.Advance(TimeSpan.FromSeconds(1));
        var second = await refresher.GetOrRefreshAsync(
            "conn:1",
            seed,
            _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(EphemeralSecretResult.Ok("refreshed-token-secret", clock.GetUtcNow().AddHours(1)));
            },
            CancellationToken.None);

        second.Succeeded.ShouldBeTrue();
        second.Secret!.Value.ShouldBe("refreshed-token-secret");
        refreshCalls.ShouldBe(1);

        // Still fresh (> 60s): cached value reused with no extra refresh.
        clock.Advance(TimeSpan.FromMinutes(30));
        var third = await refresher.GetOrRefreshAsync(
            "conn:1",
            seed,
            _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(EphemeralSecretResult.Ok("should-not-happen", clock.GetUtcNow().AddHours(1)));
            },
            CancellationToken.None);

        third.Succeeded.ShouldBeTrue();
        third.Secret!.Value.ShouldBe("refreshed-token-secret");
        refreshCalls.ShouldBe(1);
    }

    [Fact]
    public async Task deduplicates_concurrent_refreshes_with_single_flight()
    {
        var start = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var refresher = new EphemeralSecretRefresher(clock);
        var refreshCalls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var expiredSeed = new EphemeralSecretValue("expired-token", start.AddSeconds(30));

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => refresher.GetOrRefreshAsync(
                "conn:single-flight",
                expiredSeed,
                async _ =>
                {
                    Interlocked.Increment(ref refreshCalls);
                    entered.TrySetResult();
                    await release.Task;
                    return EphemeralSecretResult.Ok("fresh-shared-token", clock.GetUtcNow().AddMinutes(45));
                },
                CancellationToken.None).AsTask())
            .ToArray();

        await entered.Task;
        await Task.Delay(30);
        refreshCalls.ShouldBe(1);

        release.SetResult();
        var results = await Task.WhenAll(tasks);

        refreshCalls.ShouldBe(1);
        foreach (var r in results)
        {
            r.Succeeded.ShouldBeTrue();
            r.Secret!.Value.ShouldBe("fresh-shared-token");
        }
    }

    [Fact]
    public async Task does_not_refresh_when_idle_and_returns_typed_failure_on_error()
    {
        var start = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var refresher = new EphemeralSecretRefresher(clock);
        var refreshCalls = 0;

        // Advancing time with no demand triggers zero background refreshes.
        clock.Advance(TimeSpan.FromHours(5));
        refreshCalls.ShouldBe(0);

        var failure = await refresher.GetOrRefreshAsync(
            "conn:revoked",
            new EphemeralSecretValue("old-secret-value", start.AddMinutes(5)),
            _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(EphemeralSecretResult.Fail("invalid_grant: token revoked"));
            },
            CancellationToken.None);

        refreshCalls.ShouldBe(1);
        failure.Succeeded.ShouldBeFalse();
        failure.Secret.ShouldBeNull();
        failure.Error.ShouldBe("invalid_grant: token revoked");
        failure.ToString().ShouldNotContain("old-secret-value");
    }

    [Fact]
    public void to_string_never_leaks_secret_values()
    {
        const string secret = "gho_super_secret_token_value_123456";
        var value = new EphemeralSecretValue(secret, DateTimeOffset.UtcNow.AddHours(1));
        var ok = EphemeralSecretResult.Ok(value);
        var fail = EphemeralSecretResult.Fail("Token refresh failed.");
        var refresher = new EphemeralSecretRefresher();
        var entry = new SecretInjectionEntry(
            "GITHUB_TOKEN",
            SecretInjectionLease.NewPlaceholder(),
            new StaticTestSource("conn:leak", ok),
            ["api.github.com"]);

        value.ToString().ShouldNotContain(secret);
        ok.ToString().ShouldNotContain(secret);
        fail.ToString().ShouldNotContain(secret);
        refresher.ToString().ShouldNotContain(secret);
        entry.ToString().ShouldNotContain(secret);
    }

    [Fact]
    public void connection_bind_stays_backward_compatible_and_distinct_from_bind_refresh()
    {
        var tempDir = Directory.CreateTempSubdirectory("meshstead-conn-bind-test-");
        try
        {
            var key = SecretKey.LoadOrCreate(tempDir.FullName, NullLogger.Instance);
            var conn = new Connection
            {
                Id = Guid.NewGuid(),
                OrgId = Guid.NewGuid(),
                Owner = Guid.NewGuid(),
                Kind = "github",
                Account = "octocat",
                Origins = ["https://api.github.com:443"],
                CommitName = "Octo Cat",
                CommitEmail = "octocat@example.com",
                SecretBlobId = Guid.NewGuid(),
                ConnectedAt = DateTimeOffset.UtcNow,
            };

            // Simulate an existing APPSVR2 row sealed before refresh-token columns existed.
            var legacyBinding = new SecretBinding(
                conn.OrgId, conn.Owner, conn.Id, conn.Kind, conn.Account, conn.Origins, conn.CommitName, conn.CommitEmail);
            var sealedAccess = SecretBox.Seal("access-token-abc", legacyBinding, key);

            // Populate all new optional metadata fields.
            conn.RefreshTokenBlobId = Guid.NewGuid();
            conn.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1);
            conn.ReconnectRequired = true;
            conn.LastRefreshError = "invalid_grant";
            conn.LastRefreshedAt = DateTimeOffset.UtcNow;

            // Existing access-token blob must still open with Connection.Bind().
            SecretBox.TryOpen(sealedAccess, conn.Bind(), key, out var openedAccess).ShouldBeTrue();
            openedAccess.ShouldBe("access-token-abc");

            // Refresh token sealed under BindRefresh() must NOT open under Bind(), and vice versa.
            var sealedRefresh = SecretBox.Seal("refresh-token-xyz", conn.BindRefresh(), key);
            SecretBox.TryOpen(sealedRefresh, conn.BindRefresh(), key, out var openedRefresh).ShouldBeTrue();
            openedRefresh.ShouldBe("refresh-token-xyz");
            SecretBox.TryOpen(sealedRefresh, conn.Bind(), key, out _).ShouldBeFalse();
            SecretBox.TryOpen(sealedAccess, conn.BindRefresh(), key, out _).ShouldBeFalse();
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private sealed class StaticTestSource(string key, EphemeralSecretResult result) : IEphemeralSecretSource
    {
        public string Key => key;
        public ValueTask<EphemeralSecretResult> ResolveAsync(CancellationToken ct) => ValueTask.FromResult(result);
    }
}
