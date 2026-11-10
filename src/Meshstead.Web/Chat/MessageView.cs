using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

public sealed record MessageView(Guid MessageId, Guid ThreadId, AuthorKind AuthorKind, string AuthorId, string AuthorName, string Text, DateTimeOffset At, Guid? TurnId);
