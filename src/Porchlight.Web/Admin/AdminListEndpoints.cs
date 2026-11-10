using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Porchlight.Providers;
using Porchlight.Rooms;
using Porchlight.Web.Auth;
using Porchlight.Web.Chat;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

public static class AdminRoomsEndpoint
{
    /// <summary>Every group room in the circle, for managing membership. Private rooms are never listed.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/rooms")]
    public static async Task<IReadOnlyList<RoomView>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var rooms = await session.Query<Room>()
            .Where(r => r.CircleId == caller.CircleId && r.Kind == RoomKind.Group)
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
        return rooms.Select(r => new RoomView(r.Id, r.Kind, r.Name, r.Agents, r.People, r.DefaultAgent)).ToList();
    }
}

public static class AdminProvidersEndpoint
{
    /// <summary>Names of configured model providers. Never their URLs or keys.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/providers")]
    public static IReadOnlyList<string> Get(IConfiguration config) =>
        ProviderConfiguration.Read(config).Keys.Order(StringComparer.Ordinal).ToList();
}

public static class AdminProviderModelsEndpoint
{
    /// <summary>The model ids a provider offers, asked of the provider itself. Null models = any name.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/providers/{name}/models")]
    public static async Task<ProviderModels?> Get(string name, IAgentChatClientFactory providers, CancellationToken ct) =>
        providers.HasProvider(name) ? await providers.ListModelsAsync(name, ct) : null;
}
