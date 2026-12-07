using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools;

/// <summary>
/// The egress gate's settings, from <c>Meshstead:Egress</c>: operator ceilings in the configuration, not the admin UI. The same section's
/// <c>HostAddresses</c> and <c>FloorFromInterfaces</c> are <see cref="GuardFloorOptions"/>, which the gate's connector uses as
/// <c>web_fetch</c>'s does. <see cref="EgressOptionsCheck"/> refuses a value the gate cannot use when the host starts.
/// </summary>
public sealed class EgressOptions
{
    public const string Section = GuardFloor.Section;

    /// <summary>The token the sandbox service writes in every preamble. Without one the gate's listener does not start.</summary>
    public string? Token { get; set; }

    /// <summary>The listener's port on the compose <c>sandbox</c> network; not published.</summary>
    public int Port { get; set; } = 8091;

    public int MaxOpenPerWorkspace { get; set; } = 64;

    public int AttemptsPerSecond { get; set; } = 20;

    public int AttemptBurst { get; set; } = 100;

    public int ConnectSeconds { get; set; } = 10;

    public int IdleSeconds { get; set; } = 120;

    /// <summary>Idle timeout in seconds for explicitly allowlisted destinations (e.g. long-running SSH/apt sessions).</summary>
    public int DestinationIdleSeconds { get; set; } = 600;

    public int PreambleSeconds { get; set; } = 5;

    /// <summary>
    /// The most connections the listener holds while they are still sending their preamble, before any token is checked; one more is closed
    /// at once with no answer. Bounds what unchecked sockets can hold (a buffer and up to <see cref="PreambleSeconds"/> each).
    /// </summary>
    public int MaxWaitingPreambles { get; set; } = 256;
}

/// <summary>
/// Checks <see cref="EgressOptions"/> when the host starts, so a value the gate cannot use stops the boot rather than turning every
/// refusal into a dropped connection. The port, the open limit and the connect seconds are figures a refusal names on the wire (1 to
/// 65535); the other figures are at least 1; the token is unset, or <see cref="EgressWire.MinTokenLength"/> to
/// <see cref="EgressWire.MaxTokenLength"/> printable characters with no space (the wire reads no shorter one, and a longer one could not frame
/// the longest preamble). A message never holds the token.
/// </summary>
public sealed class EgressOptionsCheck : IValidateOptions<EgressOptions>
{
    public ValidateOptionsResult Validate(string? name, EgressOptions options)
    {
        var wrong = new List<string>();
        foreach (var (setting, value) in new[]
                 {
                     (nameof(EgressOptions.Port), options.Port), (nameof(EgressOptions.MaxOpenPerWorkspace), options.MaxOpenPerWorkspace),
                     (nameof(EgressOptions.ConnectSeconds), options.ConnectSeconds),
                 })
            if (value is < 1 or > 65535) wrong.Add($"{EgressOptions.Section}:{setting} must be from 1 to 65535.");
        foreach (var (setting, value) in new[]
                 {
                     (nameof(EgressOptions.IdleSeconds), options.IdleSeconds), (nameof(EgressOptions.DestinationIdleSeconds), options.DestinationIdleSeconds),
                     (nameof(EgressOptions.PreambleSeconds), options.PreambleSeconds),
                     (nameof(EgressOptions.AttemptsPerSecond), options.AttemptsPerSecond), (nameof(EgressOptions.AttemptBurst), options.AttemptBurst),
                     (nameof(EgressOptions.MaxWaitingPreambles), options.MaxWaitingPreambles),
                 })
            if (value < 1) wrong.Add($"{EgressOptions.Section}:{setting} must be at least 1.");
        if (options.Token is { } token && (token.Length is < EgressWire.MinTokenLength or > EgressWire.MaxTokenLength || !token.All(c => c is > ' ' and <= '~')))
            wrong.Add($"{EgressOptions.Section}:Token must be at least {EgressWire.MinTokenLength} and at most {EgressWire.MaxTokenLength} printable characters with no spaces, or unset.");
        return wrong.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(wrong);
    }
}
