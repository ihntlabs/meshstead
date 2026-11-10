using Porchlight.Rooms;

namespace Porchlight.Web.Chat;

public sealed record RoomView(Guid Id, RoomKind Kind, string Name, List<string> Agents, List<Guid> People);
