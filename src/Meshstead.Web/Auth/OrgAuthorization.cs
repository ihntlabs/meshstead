using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Wolverine.Attributes;

namespace Meshstead.Web.Auth;

public static class Policies
{
    public const string Admin = "admin";
}

/// <summary>The caller must be a person in the org; with <see cref="Role"/> set, they must also hold that role.</summary>
public sealed record OrgPersonRequirement(OrgRole? Role) : IAuthorizationRequirement;

/// <remarks>An ASP.NET authorization handler, not a Wolverine message handler (the name would otherwise match).</remarks>
[WolverineIgnore]
public sealed class OrgPersonHandler(IQuerySession session) : AuthorizationHandler<OrgPersonRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, OrgPersonRequirement requirement)
    {
        if (context.User.GetPersonId() is not { } personId) return;

        var person = await session.LoadAsync<Person>(personId.Value);
        // A role this build does not know (a removed one, or one from a later build) is not in the org: it fails closed.
        if (person is null || person.DisabledAt is not null || !Enum.IsDefined(person.Role)) return;
        if (requirement.Role is { } role)
        {
            if (person.Role != role) return;
            if (context.User.HasClaim(c => c.Type == ApiKeyAuthenticationHandler.ApiKeyIdClaim)
                && !context.User.IsInRole(role.ToString()))
                return;
        }

        context.Succeed(requirement);
    }
}

public static class AuthorizationSetup
{
    public static IServiceCollection AddMeshsteadAuthorization(this IServiceCollection services)
    {
        var anyPerson = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .AddRequirements(new OrgPersonRequirement(null))
            .Build();

        services.AddScoped<IAuthorizationHandler, OrgPersonHandler>();
        services.AddAuthorizationBuilder()
            // Fail closed: anything not explicitly anonymous requires a person in the org.
            .SetFallbackPolicy(anyPerson)
            .SetDefaultPolicy(anyPerson)
            .AddPolicy(Policies.Admin, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new OrgPersonRequirement(OrgRole.Admin)));
        return services;
    }
}
