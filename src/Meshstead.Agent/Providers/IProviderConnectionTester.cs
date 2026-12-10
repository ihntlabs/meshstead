namespace Meshstead.Providers;

public sealed record ProviderTestResult(bool Ok, int ModelCount, string? Error);

public interface IProviderConnectionTester
{
    Task<ProviderTestResult> TestAsync(string kind, string? baseUrl, string? apiKey, CancellationToken ct);
}
