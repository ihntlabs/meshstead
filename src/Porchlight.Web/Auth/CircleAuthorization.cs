using Marten;
using Microsoft.AspNetCore.Authorization;
using Porchlight.Circles;
using Wolverine.Attributes;

namespace Porchlight.Web.Auth;

public static class Policies
{
    public const string Admin = "admin";
}

/// <summary>The caller must be a person in the circle; with <see cref="Role"/> set, they must also hold that role.</summary>
public sealed record CirclePersonRequirement(CircleRole? Role) : IAuthorizationRequirement;

/// <remarks>An ASP.NET authorization handler, not a Wolverine message handler (the name would otherwise match).</remarks>
[WolverineIgnore]
public sealed class CirclePersonHandler(IQuerySession session) : AuthorizationHandler<CirclePersonRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, CirclePersonRequirement requirement)
    {
        if (context.User.GetPersonId() is not { } personId) return;

        var person = await session.LoadAsync<Person>(personId.Value);
        if (person is null) return;
        if (requirement.Role is { } role && person.Role != role) return;

        context.Succeed(requirement);
    }
}

public static class AuthorizationSetup
{
    public static IServiceCollection AddPorchlightAuthorization(this IServiceCollection services)
    {
        var anyPerson = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .AddRequirements(new CirclePersonRequirement(null))
            .Build();

        services.AddScoped<IAuthorizationHandler, CirclePersonHandler>();
        services.AddAuthorizationBuilder()
            // Fail closed: anything not explicitly anonymous requires a person in the circle.
            .SetFallbackPolicy(anyPerson)
            .SetDefaultPolicy(anyPerson)
            .AddPolicy(Policies.Admin, p => p
                .RequireAuthenticatedUser()
                .AddRequirements(new CirclePersonRequirement(CircleRole.Admin)));
        return services;
    }
}
