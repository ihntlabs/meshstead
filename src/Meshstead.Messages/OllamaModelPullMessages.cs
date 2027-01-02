using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Published after an <c>OllamaModelPull</c> row is queued so the background worker streams <c>POST /api/pull</c>.</summary>
[MessageIdentity("meshstead.providers.run-ollama-pull.v1")]
public sealed record RunOllamaModelPull(Guid PullId);
