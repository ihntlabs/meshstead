namespace Meshstead.Rooms;

/// <summary>
/// One reasoning item a provider returned encrypted (a ChatGPT account's): its id, its summary (scrubbed of held secrets) and
/// the encrypted blob, which only that provider can read. Sent back to the same sign-in on the same turn's later steps only.
/// </summary>
public sealed record ReasoningItem(string? Id, string? Summary, string Encrypted);
