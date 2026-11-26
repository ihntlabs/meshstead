namespace Meshstead.Web.Chat;

/// <summary>
/// A chat as a room's list shows it. <see cref="CanDelete"/> says whether the caller may delete it for everyone
/// (<see cref="Lifecycle.ThreadDeleteAuthority"/>); trailing and optional, so an older client reads it as before.
/// </summary>
public sealed record ThreadView(Guid Id, string Title, DateTimeOffset StartedAt, IReadOnlyList<Listening> Listening, bool CanDelete = false, bool OffRecord = false);
