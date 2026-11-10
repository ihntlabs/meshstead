using Microsoft.AspNetCore.Mvc;
using Porchlight.Providers;
using Porchlight.Web.Setup;

namespace Porchlight.Web.Admin;

internal static class AgentRules
{
    public const int MaxSoulLength = 100_000;

    public static ProblemDetails? Check(string displayName, string? soul, string provider, string model, IAgentChatClientFactory providers)
    {
        if (Names.Invalid(displayName))
            return new ProblemDetails { Status = 400, Title = "A display name is required (up to 100 characters)." };
        if ((soul?.Length ?? 0) > MaxSoulLength)
            return new ProblemDetails { Status = 400, Title = "The soul is too long." };
        if (string.IsNullOrWhiteSpace(provider) || !providers.HasProvider(provider))
            return new ProblemDetails { Status = 400, Title = $"Unknown provider '{provider}'." };
        if (string.IsNullOrWhiteSpace(model))
            return new ProblemDetails { Status = 400, Title = "A model is required." };
        return null;
    }

    /// <summary>
    /// Refuses a model the provider says it doesn't offer. When the provider can't be asked, the save
    /// goes through: an outage shouldn't block editing a persona, and a wrong name still shows up,
    /// with the provider's reason, on the first failed turn.
    /// </summary>
    public static async Task<ProblemDetails?> CheckModelAsync(string provider, string model, IAgentChatClientFactory providers, CancellationToken ct)
    {
        var offered = (await providers.ListModelsAsync(provider, ct)).Models;
        if (offered is null || offered.Contains(model.Trim(), StringComparer.Ordinal)) return null;
        var list = string.Join(", ", offered.Take(30)) + (offered.Count > 30 ? ", …" : "");
        return new ProblemDetails { Status = 400, Title = $"{provider} doesn't offer a model named '{model.Trim()}'. It offers: {list}." };
    }
}
