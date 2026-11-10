
namespace Porchlight.Web.Setup;

public static class Names
{
    public const int MaxLength = 100;
    public static bool Invalid(string? s) => string.IsNullOrWhiteSpace(s) || s.Trim().Length > MaxLength;
}
