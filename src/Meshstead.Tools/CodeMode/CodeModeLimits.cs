namespace Meshstead.Tools.CodeMode;

/// <summary>
/// Hard protocol, concurrency, timeout, and size limits enforced by <see cref="CodeModeBroker"/> and
/// <see cref="CodeModeLease"/> for sandboxed programmatic tool calling over <c>http://tools.meshstead.internal</c>.
/// </summary>
public static class CodeModeLimits
{
    public const string VirtualHost = "tools.meshstead.internal";
    public const int VirtualPort = 80;
    public const string VirtualBaseUrl = "http://tools.meshstead.internal";

    public const int MaxCallsPerLease = 25;
    public const int MaxDiscoveryCallsPerLease = 25;
    public const int MaxBatchSize = 8;
    public const int MaxConcurrencyPerLease = 4;
    public const int MaxRequestBodyBytes = 64 * 1024;
    public const int MaxPerCallResultChars = 32_768;
    public const int MaxSingleResponseBytes = 256 * 1024;
    public const int MaxTotalResponseBytesPerLease = 1_048_576;
    public const int MaxCallIdLength = 64;
    public const int MaxToolNameLength = 128;
    public const int ScanMarginChars = 4_096;

    public static readonly TimeSpan PerCallTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromMilliseconds(500);
}
