namespace Meshstead.Channels;

/// <summary>Thrown when a channel returns a transient failure so Wolverine retries delivery safely.</summary>
public sealed class ChannelTransientException(string channelId, int? statusCode, string? reason)
    : Exception($"Channel '{channelId}' transient failure ({statusCode}): {reason}");
