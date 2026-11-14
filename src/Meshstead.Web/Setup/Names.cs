
using Meshstead.Agents;

namespace Meshstead.Web.Setup;

public static class Names
{
    public const int MaxLength = AgentDefinition.MaxNameLength;
    public static bool Invalid(string? s) => string.IsNullOrWhiteSpace(s) || s.Trim().Length > MaxLength;
}
