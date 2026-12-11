using System.Globalization;
using System.Net.Http;

namespace Meshstead.Providers;

/// <summary>Parses HTTP <c>Retry-After</c> headers (delta-seconds or IMF-fixdate / HTTP-date).</summary>
public static class RetryAfterParser
{
    public static TimeSpan? Parse(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter is { } header)
        {
            if (header.Delta is { } delta)
                return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
            if (header.Date is { } date)
            {
                var diff = date - now;
                return diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
            }
        }

        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            foreach (var raw in values)
            {
                if (Parse(raw, now) is { } parsed)
                    return parsed;
            }
        }

        return null;
    }

    public static TimeSpan? Parse(string? rawValue, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return null;
        var trimmed = rawValue.Trim();

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && !double.IsNaN(seconds) && !double.IsInfinity(seconds) && seconds >= 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
        {
            var diff = date - now;
            return diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
        }

        return null;
    }
}
