using Meshstead.Circles;

namespace Meshstead.Web.Auth;

public sealed record MeResponse(Guid PersonId, string DisplayName, CircleRole Role, string CircleName);
