using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Daily rollup that aggregates <c>ProviderCallRecord</c> and <c>BackgroundProviderCallRecord</c> rows older than
/// 90 days into <c>ProviderCallDailyRollup</c> documents and deletes the rolled-up raw rows atomically.
/// </summary>
[MessageIdentity("meshstead.lifecycle.rollup-provider-calls.v1")]
public sealed record RollupProviderCalls(DateTimeOffset Occurrence)
{
    public const string ScheduleName = "RollupProviderCalls";
}
