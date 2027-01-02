using Meshstead.Providers;
using Wolverine.Http;

namespace Meshstead.Web.Admin.Ollama;

public sealed record InstalledOllamaModelView(
    string Model,
    long SizeBytes,
    string? Digest,
    DateTimeOffset? ModifiedAt,
    string? Family,
    string? ParameterSize,
    string? QuantizationLevel,
    IReadOnlyList<string> ReferencedByAgents,
    IReadOnlyList<string> ReferencedByCapabilities);

public sealed record OllamaCatalogView(
    string Provider,
    OllamaCatalogStatus Status,
    IReadOnlyList<InstalledOllamaModelView> Models,
    string? Error);

public sealed record OllamaModelPullView(
    Guid Id,
    string Provider,
    string Model,
    OllamaModelPullStatus Status,
    string Phase,
    string? CurrentDigest,
    long CompletedBytes,
    long TotalBytes,
    int? Percent,
    string? Error,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt)
{
    public static OllamaModelPullView From(OllamaModelPull p) => new(
        p.Id,
        p.ProviderName,
        p.ModelName,
        p.Status,
        p.Phase,
        p.CurrentDigest,
        p.CompletedBytes,
        p.TotalBytes,
        p.Percent,
        p.Error,
        p.StartedAt,
        p.UpdatedAt,
        p.CompletedAt);
}

public sealed record StartOllamaModelPullRequest(string Model);

public sealed record OllamaModelPullAccepted(
    Guid Id,
    string Provider,
    string Model,
    OllamaModelPullStatus Status,
    string Phase,
    DateTimeOffset StartedAt)
    : AcceptResponse($"/api/admin/providers/{Uri.EscapeDataString(Provider)}/ollama/pulls");
