namespace Meshstead.Tools;

public sealed class SandboxOptions
{
    public const string Section = "Meshstead:Sandbox";
    /// <summary>The shortest token the core will send; the sandbox service refuses to start with a shorter one.</summary>
    public const int MinTokenLength = 32;
    public string? Url { get; set; }
    public string? Token { get; set; }
}
