using Meshstead.Extensions;
using Meshstead.Mcp;
using Meshstead.Skills;
using Meshstead.Tools.Vetting;

namespace Meshstead.Web.Admin;

/// <summary>One actionable static-disclosure or sandboxed dry-run finding returned on the wire.</summary>
public sealed record VettingFindingView(
    FindingSeverity Severity,
    CapabilitySignalKind Kind,
    string Target,
    string Detail)
{
    public static VettingFindingView Of(CapabilityFinding f) =>
        new(f.Severity, f.Kind, f.Target, f.Detail);
}

/// <summary>Static capability scan result for one bundled executable script.</summary>
public sealed record VettingExecutableScanView(
    string Path,
    string Runtime,
    bool ReadsEnvironment,
    bool UsesNetwork,
    bool SpawnsSubprocess,
    bool TouchesOutsideWorkspace,
    IReadOnlyList<VettingFindingView> Findings)
{
    public static VettingExecutableScanView Of(ExecutableScanReport r) =>
        new(
            r.Path,
            r.Runtime,
            r.ReadsEnvironment,
            r.UsesNetwork,
            r.SpawnsSubprocess,
            r.TouchesOutsideWorkspace,
            [.. r.Findings.Select(VettingFindingView.Of)]);
}

/// <summary>Capability summary for a single discovered MCP tool (annotations, MCP App UI URI, visibility).</summary>
public sealed record VettingMcpToolView(
    string RemoteName,
    string ToolName,
    bool ReadOnlyHint,
    bool DestructiveHint,
    string? UiResourceUri,
    bool ModelVisible,
    bool AppVisible,
    IReadOnlyList<string> CspDomains)
{
    public static VettingMcpToolView Of(McpToolCapabilitySummary t) =>
        new(
            t.RemoteName,
            t.ToolName,
            t.ReadOnlyHint,
            t.DestructiveHint,
            t.UiResourceUri,
            t.ModelVisible,
            t.AppVisible,
            t.CspDomains);

    public static VettingMcpToolView Of(McpToolSpec t) =>
        new(
            t.RemoteName,
            t.ToolName,
            t.ReadOnlyHint,
            t.DestructiveHint,
            t.UiResourceUri,
            t.ModelVisible,
            t.AppVisible,
            []);
}

/// <summary>One disclosed environment variable entry with suspicious-key flagging (never contains secret values).</summary>
public sealed record VettingEnvEntryView(
    string Key,
    string? Value,
    bool IsSecret,
    bool IsSuspicious)
{
    public static VettingEnvEntryView Of(EnvEntryDisclosure e) =>
        new(e.Key, e.Value, e.IsSecret, e.IsSuspicious);
}

/// <summary>Static capability disclosure for one MCP server.</summary>
public sealed record VettingMcpServerView(
    string Slug,
    string Name,
    string Transport,
    string? Command,
    IReadOnlyList<string> Args,
    string? Url,
    string AuthKind,
    string? AuthHeaderName,
    IReadOnlyList<string> NetworkHosts,
    IReadOnlyList<string> SecretEnvKeys,
    IReadOnlyList<VettingEnvEntryView> PlainEnv,
    bool RequiresAuthSecret,
    IReadOnlyList<VettingMcpToolView> DiscoveredTools,
    IReadOnlyList<VettingFindingView> Findings)
{
    public static VettingMcpServerView Of(McpServerDisclosure s) =>
        new(
            s.Slug,
            s.Name,
            McpRules.ToWireTransportKind(s.Transport),
            s.Command,
            s.Args,
            s.Url,
            McpRules.ToWireAuthKind(s.AuthKind),
            s.AuthHeaderName,
            s.NetworkHosts,
            s.SecretEnvKeys,
            [.. s.PlainEnv.Select(VettingEnvEntryView.Of)],
            s.RequiresAuthSecret,
            [.. s.DiscoveredTools.Select(VettingMcpToolView.Of)],
            [.. s.Findings.Select(VettingFindingView.Of)]);
}

/// <summary>Static capability disclosure for one skill bundle.</summary>
public sealed record VettingSkillDisclosureView(
    string Name,
    string Description,
    int FileCount,
    int ExecutableCount,
    IReadOnlyList<VettingExecutableScanView> Executables,
    IReadOnlyList<VettingFindingView> Findings)
{
    public static VettingSkillDisclosureView Of(SkillDisclosure s) =>
        new(
            s.Name,
            s.Description,
            s.FileCount,
            s.ExecutableCount,
            [.. s.Executables.Select(VettingExecutableScanView.Of)],
            [.. s.Findings.Select(VettingFindingView.Of)]);
}

/// <summary>Complete static capability disclosure view returned on previews and vetting reports.</summary>
public sealed record CapabilityDisclosureView(
    DisclosureRiskLevel RiskLevel,
    bool HasStdioCommands,
    bool HasExecutableFiles,
    bool HasCriticalFindings,
    bool HasHiddenUnicode,
    IReadOnlyList<string> NetworkHosts,
    IReadOnlyList<string> RequiredSecretKeys,
    IReadOnlyList<string> ExecutablePaths,
    IReadOnlyList<string> McpAppUiResources,
    IReadOnlyList<VettingMcpServerView> McpServers,
    IReadOnlyList<VettingSkillDisclosureView> Skills,
    IReadOnlyList<VettingFindingView> Findings,
    IReadOnlyList<string> Warnings)
{
    public static CapabilityDisclosureView Of(CapabilityDisclosureReport r) =>
        new(
            r.RiskLevel,
            r.HasStdioCommands,
            r.HasExecutableFiles,
            r.HasCriticalFindings,
            r.HasHiddenUnicode,
            r.NetworkHosts,
            r.RequiredSecretKeys,
            r.ExecutablePaths,
            r.McpAppUiResources,
            [.. r.McpServers.Select(VettingMcpServerView.Of)],
            [.. r.Skills.Select(VettingSkillDisclosureView.Of)],
            [.. r.Findings.Select(VettingFindingView.Of)],
            r.Warnings);
}

/// <summary>Dry-run sandbox probe result for one bundled skill executable.</summary>
public sealed record VettingExecutableProbeView(
    string Path,
    string Runtime,
    bool SyntaxOk,
    int? ExitCode,
    bool TimedOut,
    bool NetworkBlocked,
    bool CanaryLeaked,
    VettingStatus Status,
    string Trace)
{
    public static VettingExecutableProbeView Of(ExecutableProbeResult p) =>
        new(
            p.Path,
            p.Runtime,
            p.SyntaxOk,
            p.ExitCode,
            p.TimedOut,
            p.NetworkBlocked,
            p.CanaryLeaked,
            p.Status,
            p.Trace);
}

/// <summary>Dry-run sandbox probe result for one <c>stdio</c> MCP server.</summary>
public sealed record VettingMcpProbeView(
    string Slug,
    string Command,
    bool HandshakeOk,
    bool TimedOut,
    bool NetworkBlocked,
    bool CanaryLeaked,
    VettingStatus Status,
    IReadOnlyList<VettingMcpToolView> DiscoveredTools,
    string Trace)
{
    public static VettingMcpProbeView Of(McpStdioProbeResult p) =>
        new(
            p.Slug,
            p.Command,
            p.HandshakeOk,
            p.TimedOut,
            p.NetworkBlocked,
            p.CanaryLeaked,
            p.Status,
            [.. p.DiscoveredTools.Select(VettingMcpToolView.Of)],
            p.Trace);
}

/// <summary>Combined static disclosure and optional sandboxed dry-run vetting report view.</summary>
public sealed record VettingReportView(
    CapabilityDisclosureView Disclosure,
    VettingStatus OverallStatus,
    bool DryRunExecuted,
    bool CanaryLeaked,
    IReadOnlyList<VettingExecutableProbeView> ExecutableProbes,
    IReadOnlyList<VettingMcpProbeView> McpProbes,
    IReadOnlyList<VettingFindingView> CombinedFindings,
    string? Summary,
    long ElapsedMs)
{
    public static VettingReportView Of(
        ExtensionVettingReport report,
        IReadOnlyList<CapabilityFinding>? extraFindings = null)
    {
        var disclosure = report.Disclosure;
        var combined = report.CombinedFindings;
        var overallStatus = report.OverallStatus;

        if (extraFindings is { Count: > 0 })
        {
            var mergedDisclosureFindings = new List<CapabilityFinding>(disclosure.Findings.Count + extraFindings.Count);
            mergedDisclosureFindings.AddRange(disclosure.Findings);
            mergedDisclosureFindings.AddRange(extraFindings);

            var hasCritical = disclosure.HasCriticalFindings
                || extraFindings.Any(f => f.Severity == FindingSeverity.Critical);
            var riskLevel = CapabilityDisclosure.ComputeRiskLevel(
                mergedDisclosureFindings,
                disclosure.HasStdioCommands,
                disclosure.HasExecutableFiles);

            disclosure = disclosure with
            {
                Findings = mergedDisclosureFindings,
                HasCriticalFindings = hasCritical,
                RiskLevel = riskLevel,
            };

            var mergedCombined = new List<CapabilityFinding>(combined.Count + extraFindings.Count);
            mergedCombined.AddRange(combined);
            mergedCombined.AddRange(extraFindings);
            combined = mergedCombined;

            if (extraFindings.Any(f => f.Severity == FindingSeverity.Critical))
            {
                overallStatus = VettingStatus.Critical;
            }
            else if (extraFindings.Any(f => f.Severity == FindingSeverity.Warning)
                && overallStatus is VettingStatus.Passed or VettingStatus.StaticOnly or VettingStatus.Skipped)
            {
                overallStatus = VettingStatus.Warning;
            }
        }

        return new(
            CapabilityDisclosureView.Of(disclosure),
            overallStatus,
            report.DryRunExecuted,
            report.CanaryLeaked,
            [.. report.ExecutableProbes.Select(VettingExecutableProbeView.Of)],
            [.. report.McpProbes.Select(VettingMcpProbeView.Of)],
            [.. combined.Select(VettingFindingView.Of)],
            report.Summary,
            Math.Max(0L, (long)report.Elapsed.TotalMilliseconds));
    }
}

/// <summary>Response for <c>POST /api/agents/{agentId}/skills/vet</c> and <c>POST /api/skills/shared/vet</c>.</summary>
public sealed record SkillVettingView(
    string Name,
    string Description,
    int FileCount,
    bool HasExecutables,
    IReadOnlyList<string> ExecutablePaths,
    IReadOnlyList<string> Dropped,
    VettingReportView Report)
{
    public static SkillVettingView Of(SkillPack pack, ExtensionVettingReport report)
    {
        var executablePaths = pack.Files
            .Where(f => ScriptStaticScanner.IsExecutablePath(f.Path))
            .Select(f => f.Path)
            .Order(StringComparer.Ordinal)
            .ToList();

        return new(
            pack.Name,
            pack.Description,
            pack.Files.Count,
            executablePaths.Count > 0,
            executablePaths,
            pack.Dropped,
            VettingReportView.Of(report));
    }
}
