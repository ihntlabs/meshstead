using System.Text.RegularExpressions;

namespace Meshstead.Sandbox.Protocol;

public static partial class WorkspaceKey
{
    public static string ForPerson(Guid person, string agent) => $"p-{person:N}-{agent}";
    public static string ForRoom(Guid room) => $"r-{room:N}";
    /// <summary>
    /// A scratch workspace: empty when it is made, no checkpoint ever, and deleted by the sandbox once the run in it ends.
    /// <paramref name="run"/> is whatever the caller keys the scratch run by.
    /// </summary>
    public static string ForScratch(Guid run) => $"s-{run:N}";

    [GeneratedRegex(@"^(p-[0-9a-f]{32}-[a-z][a-z0-9-]{1,31}|r-[0-9a-f]{32}|s-[0-9a-f]{32})\z")]
    private static partial Regex Valid();

    /// <summary>True only for exactly what the three methods above produce: ^(p-[0-9a-f]{32}-[a-z][a-z0-9-]{1,31}|r-[0-9a-f]{32}|s-[0-9a-f]{32})\z</summary>
    public static bool IsValid(string? key) => key is not null && Valid().IsMatch(key);

    /// <summary>True for a valid key made by <see cref="ForScratch"/>.</summary>
    public static bool IsScratch(string? key) => IsValid(key) && key![0] == 's';
}
