
namespace Meshstead.Web.Chat;

public sealed record ThreadView(Guid Id, string Title, DateTimeOffset StartedAt, IReadOnlyList<Listening> Listening);
