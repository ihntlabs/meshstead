using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

/// <summary>One person's active chat yolo mode in a thread.</summary>
public sealed record ActiveYolo(Guid PersonId, DateTimeOffset Until);

/// <summary>Warm prompt-cache entry for one agent in a thread.</summary>
public sealed record PromptCacheEntryView(
    string Agent,
    string Tier,
    int TtlSeconds,
    DateTimeOffset WarmUntil,
    double ExpiresInSeconds,
    string Provider,
    string Model,
    long? LastCacheCreationTokens = null,
    long? LastCacheReadTokens = null);

/// <summary>A linked child branch created from <see cref="SourceMessageId"/> on a thread.</summary>
public sealed record ThreadBranchView(Guid ThreadId, string Title, Guid SourceMessageId, DateTimeOffset At);

/// <summary>
/// A chat as a room's list shows it. <see cref="CanDelete"/> says whether the caller may delete it for everyone
/// (<see cref="Lifecycle.ThreadDeleteAuthority"/>); trailing and optional, so an older client reads it as before.
/// </summary>
public sealed record ThreadView(Guid Id, string Title, DateTimeOffset StartedAt, IReadOnlyList<Listening> Listening, bool CanDelete = false, bool OffRecord = false,
    IReadOnlyList<ActiveYolo>? Yolo = null, DateTimeOffset? LastMessageAt = null, bool HasUnread = false,
    NotificationLevel NotificationLevel = NotificationLevel.All, DateTimeOffset? MutedUntil = null, bool IsMain = false,
    IReadOnlyList<PromptCacheEntryView>? PromptCache = null,
    Guid? ContinuedFromThreadId = null, string? ContinuedFromTitle = null,
    Guid? ContinuedToThreadId = null, string? ContinuedToTitle = null,
    int CompactionCount = 0,
    Guid? BranchedFromThreadId = null, string? BranchedFromTitle = null, Guid? BranchedFromMessageId = null,
    IReadOnlyList<ThreadBranchView>? Branches = null,
    DateTimeOffset? PinnedAt = null);
