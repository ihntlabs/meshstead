using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

public sealed record RoomView(Guid Id, RoomKind Kind, string Name, List<string> Agents, List<Guid> People);
