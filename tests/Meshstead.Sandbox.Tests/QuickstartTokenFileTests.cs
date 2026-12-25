using Meshstead.Protocol;

namespace Meshstead.Sandbox.Tests;

public sealed class QuickstartTokenFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"meshstead-qstokens-{Guid.NewGuid():N}");

    [Fact]
    public void creates_and_reuses_a_64_char_hex_token()
    {
        var first = QuickstartTokenFile.GetOrCreate(_dir, "sandbox.token");
        first.Length.ShouldBe(64);
        first.ShouldAllBe(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        var second = QuickstartTokenFile.GetOrCreate(_dir, "sandbox.token");
        second.ShouldBe(first);
    }

    [Fact]
    public async Task concurrent_callers_converge_to_the_same_token()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => QuickstartTokenFile.GetOrCreate(_dir, "egress.token"))));

        results.Distinct(StringComparer.Ordinal).Count().ShouldBe(1);
        results[0].Length.ShouldBe(64);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("")]
    public void rejects_invalid_file_names(string name)
    {
        Should.Throw<ArgumentException>(() => QuickstartTokenFile.GetOrCreate(_dir, name));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // Best-effort test cleanup.
        }
    }
}
