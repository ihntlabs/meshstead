using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Marten.Schema;

namespace Meshstead.Rooms;

/// <summary>
/// Daily aggregated provider-call totals rolled up from <see cref="ProviderCallRecord"/> and
/// <see cref="BackgroundProviderCallRecord"/> rows older than 90 days.
/// </summary>
public sealed class ProviderCallDailyRollup
{
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public DateOnly Day { get; set; }
    public DateTimeOffset DayStartUtc { get; set; }
    public Guid? PersonId { get; set; }
    public string Agent { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public int Calls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedInputTokens { get; set; }

    [Version]
    public Guid Version { get; set; }

    /// <summary>
    /// Builds a deterministic document ID for a daily rollup bucket, length-prefixing and hashing
    /// <c>(agent, provider, model)</c> with 128 bits (32 lowercase hex chars) of SHA-256 so field boundaries
    /// never collide and keys remain compact.
    /// </summary>
    public static string KeyFor(Guid orgId, DateOnly day, Guid? personId, string agent, string provider, string model)
    {
        var normalizedPerson = personId is { } p && p != Guid.Empty ? p.ToString("N") : "none";
        var a = agent ?? "";
        var pr = provider ?? "";
        var m = model ?? "";
        var composite = string.Create(
            CultureInfo.InvariantCulture,
            $"{a.Length}:{a}\0{pr.Length}:{pr}\0{m.Length}:{m}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(composite));
        var hex = Convert.ToHexStringLower(hash.AsSpan(0, 16));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{orgId:N}:{day:yyyy-MM-dd}:{normalizedPerson}:{hex}");
    }
}
