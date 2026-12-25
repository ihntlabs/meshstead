using Meshstead.Extensions;
using Meshstead.Mcp;
using Meshstead.Skills;

namespace Meshstead.Tools.Vetting;

/// <summary>Outcome classification of a capability disclosure and optional sandboxed dry-run vetting run.</summary>
public enum VettingStatus
{
    StaticOnly = 0,
    Passed = 1,
    Warning = 2,
    NeedsNetworkInstall = 3,
    Critical = 4,
    Skipped = 5,
    Unavailable = 6,
}

/// <summary>Result of dry-run vetting a single bundled skill executable inside a networkless scratch sandbox.</summary>
public sealed record ExecutableProbeResult(
    string Path,
    string Runtime,
    bool SyntaxOk,
    int? ExitCode,
    bool TimedOut,
    bool NetworkBlocked,
    bool CanaryLeaked,
    VettingStatus Status,
    string Trace);

/// <summary>Result of dry-run vetting a single <c>stdio</c> MCP server inside a networkless scratch sandbox.</summary>
public sealed record McpStdioProbeResult(
    string Slug,
    string Command,
    bool HandshakeOk,
    bool TimedOut,
    bool NetworkBlocked,
    bool CanaryLeaked,
    VettingStatus Status,
    IReadOnlyList<McpToolSpec> DiscoveredTools,
    string Trace);

/// <summary>
/// Combined static capability disclosure and optional sandboxed dry-run vetting report.
/// Contains zero real secrets, zero <see cref="Dictionary{TKey,TValue}"/> fields, and all trace/metadata
/// strings are sanitized via <c>InvisibleUnicode.Sanitize</c> and <c>AnswerText.Clean</c>.
/// </summary>
public sealed record ExtensionVettingReport(
    CapabilityDisclosureReport Disclosure,
    VettingStatus OverallStatus,
    bool DryRunExecuted,
    bool CanaryLeaked,
    IReadOnlyList<ExecutableProbeResult> ExecutableProbes,
    IReadOnlyList<McpStdioProbeResult> McpProbes,
    IReadOnlyList<CapabilityFinding> CombinedFindings,
    string? Summary,
    TimeSpan Elapsed);

/// <summary>
/// Pre-secret vetting runner for third-party Extension Packs, MCP servers, and skills.
/// Static disclosure always executes with zero I/O; dynamic dry-runs execute exclusively in disposable
/// networkless scratch workspaces (<c>s-&lt;guid&gt;</c>) with synthetic decoy canary secrets.
/// </summary>
public interface IExtensionVettingRunner
{
    Task<ExtensionVettingReport> VetPackAsync(
        ParsedExtensionPack pack,
        bool dryRun,
        CancellationToken ct = default);

    Task<ExtensionVettingReport> VetMcpServerAsync(
        McpServerVettingSpec spec,
        bool dryRun,
        IReadOnlyList<CapabilityFinding>? extraFindings = null,
        CancellationToken ct = default);

    Task<ExtensionVettingReport> VetSkillAsync(
        SkillPack skill,
        bool dryRun,
        CancellationToken ct = default);
}
