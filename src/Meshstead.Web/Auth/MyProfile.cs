using Meshstead.Orgs;
using Meshstead.Web.Setup;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Auth;

/// <summary>The signed-in person's editable profile.</summary>
public sealed record MyProfileResponse(
    string DisplayName,
    string TimeZone,
    string? Location,
    UnitPreference Units,
    string? About)
{
    public static MyProfileResponse Of(Person p) =>
        new(p.DisplayName, p.TimeZone, p.Location, p.Units, p.About);
}

/// <summary>Request body for <c>PUT /api/me/profile</c>.</summary>
public sealed record UpdateMyProfile(
    string DisplayName,
    string TimeZone,
    string? Location,
    UnitPreference? Units,
    string? About);

public static class GetMyProfileEndpoint
{
    [WolverineGet("/api/me/profile")]
    public static MyProfileResponse Get([NotBody] Person caller) => MyProfileResponse.Of(caller);
}

public static class PutMyProfileEndpoint
{
    public static ProblemDetails Validate(UpdateMyProfile cmd)
    {
        if (Names.Invalid(cmd.DisplayName))
            return Refusals.BadRequest("Display name is required and must be at most 80 characters.");

        var tz = cmd.TimeZone?.Trim();
        if (!Person.IsValidTimeZone(tz))
            return Refusals.BadRequest("Choose a valid IANA time zone (for example America/New_York).");

        if (cmd.Location is { } loc && loc.Trim().Length > Person.MaxLocationLength)
            return Refusals.BadRequest($"Default location must be at most {Person.MaxLocationLength} characters.");

        if (cmd.About is { } about && about.Trim().Length > Person.MaxAboutLength)
            return Refusals.BadRequest($"About you must be at most {Person.MaxAboutLength} characters.");

        if (cmd.Units is { } u && !Enum.IsDefined(u))
            return Refusals.BadRequest("Choose Auto, Imperial, or Metric for units.");

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/me/profile")]
    public static (MyProfileResponse, IStorageAction<Person>) Put(UpdateMyProfile cmd, [NotBody] Person caller)
    {
        caller.DisplayName = cmd.DisplayName.Trim();
        caller.TimeZone = cmd.TimeZone.Trim();
        caller.Location = NormalizeOptional(cmd.Location, normalizeNewlines: false);
        caller.Units = cmd.Units ?? UnitPreference.Auto;
        caller.About = NormalizeOptional(cmd.About, normalizeNewlines: true);
        return (MyProfileResponse.Of(caller), Storage.Store(caller));
    }

    private static string? NormalizeOptional(string? value, bool normalizeNewlines)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return normalizeNewlines ? trimmed.Replace("\r\n", "\n", StringComparison.Ordinal) : trimmed;
    }
}
