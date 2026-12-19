export type DisclosureRiskLevel = 'Low' | 'Medium' | 'High' | 'Critical'

export type FindingSeverity = 'Info' | 'Warning' | 'Critical'

export type VettingStatus =
  | 'StaticOnly'
  | 'Passed'
  | 'Warning'
  | 'NeedsNetworkInstall'
  | 'Critical'
  | 'Skipped'
  | 'Unavailable'

export type CapabilitySignalKind =
  | 'HiddenUnicodeInSkill'
  | 'DangerousShellPattern'
  | 'ReadsEnvironment'
  | 'UsesNetwork'
  | 'SpawnsSubprocess'
  | 'TouchesOutsideWorkspace'
  | 'SuspiciousPlainEnv'
  | 'InsecureHttpTransport'
  | 'PrivateNetworkHost'
  | 'AuthCredentialRequired'
  | 'McpAppUiResource'
  | 'McpAppCspDomain'
  | 'CanarySecretExfiltration'
  | 'OfflinePackageInstallNeeded'
  | 'DynamicProbeFailed'
  | 'DynamicProbeTimedOut'
  | 'DynamicProbeNetworkBlocked'

export type VettingFindingView = {
  severity: FindingSeverity
  kind: CapabilitySignalKind
  target: string
  detail: string
}

export type VettingExecutableScanView = {
  path: string
  runtime: string
  readsEnvironment: boolean
  usesNetwork: boolean
  spawnsSubprocess: boolean
  touchesOutsideWorkspace: boolean
  findings: VettingFindingView[]
}

export type VettingMcpToolView = {
  remoteName: string
  toolName: string
  readOnlyHint: boolean
  destructiveHint: boolean
  uiResourceUri: string | null
  modelVisible: boolean
  appVisible: boolean
  cspDomains: string[]
}

export type VettingEnvEntryView = {
  key: string
  value: string | null
  isSecret: boolean
  isSuspicious: boolean
}

export type VettingMcpServerView = {
  slug: string
  name: string
  transport: string
  command: string | null
  args: string[]
  url: string | null
  authKind: string
  authHeaderName: string | null
  networkHosts: string[]
  secretEnvKeys: string[]
  plainEnv: VettingEnvEntryView[]
  requiresAuthSecret: boolean
  discoveredTools: VettingMcpToolView[]
  findings: VettingFindingView[]
}

export type VettingSkillDisclosureView = {
  name: string
  description: string
  fileCount: number
  executableCount: number
  executables: VettingExecutableScanView[]
  findings: VettingFindingView[]
}

export type CapabilityDisclosureView = {
  riskLevel: DisclosureRiskLevel
  hasStdioCommands: boolean
  hasExecutableFiles: boolean
  hasCriticalFindings: boolean
  hasHiddenUnicode: boolean
  networkHosts: string[]
  requiredSecretKeys: string[]
  executablePaths: string[]
  mcpAppUiResources: string[]
  mcpServers: VettingMcpServerView[]
  skills: VettingSkillDisclosureView[]
  findings: VettingFindingView[]
  warnings: string[]
}

export type VettingExecutableProbeView = {
  path: string
  runtime: string
  syntaxOk: boolean
  exitCode: number | null
  timedOut: boolean
  networkBlocked: boolean
  canaryLeaked: boolean
  status: VettingStatus
  trace: string
}

export type VettingMcpProbeView = {
  slug: string
  command: string
  handshakeOk: boolean
  timedOut: boolean
  networkBlocked: boolean
  canaryLeaked: boolean
  status: VettingStatus
  discoveredTools: VettingMcpToolView[]
  trace: string
}

export type VettingReportView = {
  disclosure: CapabilityDisclosureView
  overallStatus: VettingStatus
  dryRunExecuted: boolean
  canaryLeaked: boolean
  executableProbes: VettingExecutableProbeView[]
  mcpProbes: VettingMcpProbeView[]
  combinedFindings: VettingFindingView[]
  summary: string | null
  elapsedMs: number
}

export type SkillVettingView = {
  name: string
  description: string
  fileCount: number
  hasExecutables: boolean
  executablePaths: string[]
  dropped: string[]
  report: VettingReportView
}

export type DryRunState = 'idle' | 'running' | 'stale' | 'completed'

const SEVERITY_RANK: Record<FindingSeverity, number> = {
  Critical: 0,
  Warning: 1,
  Info: 2,
}

export function sortFindings(findings: VettingFindingView[]): VettingFindingView[] {
  return [...findings].sort((a, b) => (SEVERITY_RANK[a.severity] ?? 3) - (SEVERITY_RANK[b.severity] ?? 3))
}

export function hasCriticalVettingSignal(
  disclosure?: CapabilityDisclosureView | null,
  report?: VettingReportView | null,
): boolean {
  const effectiveDisclosure = report?.disclosure ?? disclosure
  if (effectiveDisclosure?.hasCriticalFindings || effectiveDisclosure?.riskLevel === 'Critical') return true
  if (report?.canaryLeaked || report?.overallStatus === 'Critical') return true
  if (report?.combinedFindings?.some((f) => f.severity === 'Critical')) return true
  if (effectiveDisclosure?.findings?.some((f) => f.severity === 'Critical')) return true
  return false
}

export function riskMeta(level: DisclosureRiskLevel): { label: string; className: string } {
  switch (level) {
    case 'Critical':
      return { label: 'Critical', className: 'bg-destructive/15 text-destructive border-destructive/30' }
    case 'High':
      return { label: 'High risk', className: 'bg-status-warning/15 text-status-warning border-status-warning/30' }
    case 'Medium':
      return { label: 'Medium risk', className: 'bg-status-warning/15 text-status-warning border-status-warning/25' }
    default:
      return { label: 'Low risk', className: 'bg-status-success/15 text-status-success border-status-success/25' }
  }
}

export function statusMeta(status: VettingStatus, canaryLeaked = false): { label: string; className: string } {
  if (canaryLeaked || status === 'Critical') {
    return {
      label: canaryLeaked ? 'Critical: Canary leak' : 'Critical findings',
      className: 'bg-destructive/15 text-destructive',
    }
  }
  switch (status) {
    case 'Passed':
      return { label: 'Passed', className: 'bg-status-success/15 text-status-success' }
    case 'NeedsNetworkInstall':
      return { label: 'Offline package — egress blocked', className: 'bg-status-warning/15 text-status-warning' }
    case 'Warning':
      return { label: 'Warning', className: 'bg-status-warning/15 text-status-warning' }
    case 'Skipped':
      return { label: 'Skipped', className: 'bg-muted text-muted-foreground' }
    case 'Unavailable':
      return { label: 'Unavailable', className: 'bg-muted text-muted-foreground' }
    default:
      return { label: 'Static review only', className: 'bg-muted text-muted-foreground' }
  }
}

export function severityMeta(severity: FindingSeverity): { label: string; dotClass: string; textClass: string } {
  switch (severity) {
    case 'Critical':
      return { label: 'Critical', dotClass: 'bg-destructive', textClass: 'text-destructive' }
    case 'Warning':
      return { label: 'Warning', dotClass: 'bg-status-warning', textClass: 'text-status-warning' }
    default:
      return { label: 'Info', dotClass: 'bg-muted-foreground', textClass: 'text-muted-foreground' }
  }
}

export function formatExecutableFlags(scan: VettingExecutableScanView): string[] {
  const flags: string[] = []
  if (scan.readsEnvironment) flags.push('Reads env')
  if (scan.usesNetwork) flags.push('Uses network')
  if (scan.spawnsSubprocess) flags.push('Subprocess')
  if (scan.touchesOutsideWorkspace) flags.push('Outside workspace')
  return flags
}

export function isCloudMetadataUrl(rawUrl: string): boolean {
  const trimmed = rawUrl.trim()
  if (!trimmed) return false
  let host: string
  try {
    host = new URL(trimmed).hostname.toLowerCase().replace(/^\[|\]$/g, '')
  } catch {
    return false
  }
  return (
    host === '169.254.169.254'
    || host === '169.254.170.2'
    || host === '100.100.100.200'
    || host === 'fd00:ec2::254'
    || host === 'metadata.google.internal'
    || host === 'metadata.goog'
    || host.startsWith('169.254.')
  )
}

export function mergeDiscoveredTools(report?: VettingReportView | null): VettingMcpToolView[] {
  if (!report) return []
  const byKey = new Map<string, VettingMcpToolView>()
  for (const probe of report.mcpProbes) {
    for (const tool of probe.discoveredTools) {
      byKey.set(`${probe.slug}:${tool.remoteName}`, tool)
    }
  }
  return [...byKey.values()]
}
