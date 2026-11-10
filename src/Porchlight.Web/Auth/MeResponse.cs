using Porchlight.Circles;

namespace Porchlight.Web.Auth;

public sealed record MeResponse(Guid PersonId, string DisplayName, CircleRole Role, string CircleName);
