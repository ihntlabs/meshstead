using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class AdminMcpRegistryEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/mcp/registry")]
    public static Task<McpRegistrySearchResult> Get(
        [FromQuery] string? q,
        IMcpRegistryClient registry,
        CancellationToken ct) =>
        registry.SearchAsync(q, 20, ct);
}
