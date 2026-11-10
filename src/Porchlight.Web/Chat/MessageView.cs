using Porchlight.Rooms;

namespace Porchlight.Web.Chat;

public sealed record MessageView(Guid MessageId, Guid ThreadId, AuthorKind AuthorKind, string AuthorId, string AuthorName, string Text, DateTimeOffset At, Guid? TurnId);
