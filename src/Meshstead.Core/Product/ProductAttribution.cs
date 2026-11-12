namespace Meshstead.Product;

/// <summary>
/// The product's name and its developer: the one place prompt text takes them from, so a fork or a rebrand changes only
/// this. Every agent is told both, whatever its soul says (the name line, <c>PromptBuilder.NameLine</c>).
/// </summary>
public sealed record ProductAttribution
{
    public required string Product { get; init; }
    public required string Developer { get; init; }

    public static readonly ProductAttribution Current = new() { Product = "Meshstead", Developer = "IHNT Labs" };

    /// <summary>The clause the name line ends with: "running on Meshstead, an open-source agent harness developed by IHNT Labs".</summary>
    public string RunningOn => $"running on {Product}, an open-source agent harness developed by {Developer}";
}
