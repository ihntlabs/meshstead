using System.Text.RegularExpressions;

namespace Meshstead.Sandbox.Protocol;

public static partial class WorkspaceKey
{
    public static string ForPerson(Guid person, string agent) => $"p-{person:N}-{agent}";
    public static string ForRoom(Guid room) => $"r-{room:N}";

    [GeneratedRegex(@"^(p-[0-9a-f]{32}-[a-z][a-z0-9-]{1,31}|r-[0-9a-f]{32})\z")]
    private static partial Regex Valid();

    /// <summary>True only for exactly what the two methods above produce: ^(p-[0-9a-f]{32}-[a-z][a-z0-9-]{1,31}|r-[0-9a-f]{32})\z</summary>
    public static bool IsValid(string? key) => key is not null && Valid().IsMatch(key);
}
