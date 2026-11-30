namespace Meshstead.Agents;

/// <summary>One provider and model an agent may answer with: its own, or one of its backups.</summary>
public sealed record ProviderChoice(string Provider, string Model);
