using Microsoft.AspNetCore.Identity;

namespace Meshstead.Web.Auth;

/// <summary>A login. Its id equals the <see cref="PersonId"/> of the person it belongs to.</summary>
public sealed class MeshsteadUser : IdentityUser<Guid>
{
    public Guid PersonId { get; set; }
}
