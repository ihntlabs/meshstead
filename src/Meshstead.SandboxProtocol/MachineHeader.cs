using System.Text.RegularExpressions;

namespace Meshstead.Sandbox.Protocol;

/// <summary>
/// The one header that tells the sandbox whether the agent whose workspace a request is for may run containers inside its
/// machine: <c>Meshstead-Machine: n=0</c> or <c>n=1</c>. The sandbox keeps the same text in its containers' label
/// <c>meshstead.machine</c>, so what a container was made with can be compared with what the core says now. A core of this
/// protocol (3) sends it on every request for a person's workspace; a request without it leaves a machine as it is.
/// </summary>
public static partial class MachineHeader
{
    public const string Name = "Meshstead-Machine";

    public static string Format(bool containers) => containers ? "n=1" : "n=0";

    [GeneratedRegex(@"^n=([01])\z")]
    private static partial Regex Valid();

    /// <summary>True only for exactly <c>n=0</c> or <c>n=1</c> (^n=([01])\z); anything else, null included, is false and <paramref name="containers"/> is false.</summary>
    public static bool TryParse(string? value, out bool containers)
    {
        containers = false;
        if (value is null || Valid().Match(value) is not { Success: true } match) return false;
        containers = match.Groups[1].Value == "1";
        return true;
    }
}
