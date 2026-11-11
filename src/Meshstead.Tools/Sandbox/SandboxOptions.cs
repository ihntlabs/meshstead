namespace Meshstead.Tools;

public sealed class SandboxOptions
{
    public const string Section = "Meshstead:Sandbox";
    public string? Url { get; set; }
    public string? Token { get; set; }
}
