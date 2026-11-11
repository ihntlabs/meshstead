using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Providers;

namespace Meshstead.Web.Admin;

/// <summary>The checks shared by saving and deleting a stored provider.</summary>
internal static partial class ProviderRules
{
    /// <summary>A provider name: a lowercase letter, then 1-31 lowercase letters, digits or dashes.</summary>
    [GeneratedRegex("^[a-z][a-z0-9-]{1,31}$")]
    private static partial Regex Name();

    public static bool ValidName(string? name) => name is not null && Name().IsMatch(name);

    /// <summary>409 when <paramref name="name"/> is set in the server's configuration, which the app can't change.</summary>
    public static ProblemDetails? NotConfigured(string name, ProviderDirectory directory) =>
        directory.IsConfigured(name)
            ? new ProblemDetails { Status = 409, Title = $"'{name}' is set in the server's configuration and can't be changed here." }
            : null;

    /// <summary>True for an absolute http or https address.</summary>
    public static bool ValidBaseUrl(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
