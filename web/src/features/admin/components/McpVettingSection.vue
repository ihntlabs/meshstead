<script setup lang="ts">
import { computed } from 'vue'
import CapabilityDisclosurePanel from '@/shared/components/CapabilityDisclosurePanel.vue'
import {
  hasCriticalVettingSignal,
  isCloudMetadataUrl,
  type CapabilityDisclosureView,
  type DryRunState,
  type VettingFindingView,
  type VettingReportView,
} from '@/shared/types/vetting'
import type { EnvRow } from '../composables/useIntegrations'
import { parseMcpArgs } from '../mcpPresets'

const props = defineProps<{
  transport: 'http' | 'stdio'
  name: string
  slug: string
  command: string
  argsText: string
  url: string
  authKind: 'none' | 'bearer' | 'header' | 'oauth'
  authHeaderName: string
  envRows: EnvRow[]
  report: VettingReportView | null
  state: DryRunState
  error: string | null
}>()

const emit = defineEmits<{
  dryRun: []
}>()

const acknowledged = defineModel<boolean>('acknowledged', { default: false })

const canDryRun = computed(() =>
  props.transport === 'stdio' ? props.command.trim().length > 0 : props.url.trim().length > 0,
)

const dryRunLabel = computed(() =>
  props.transport === 'http' ? 'Check server URL' : 'Run sandboxed dry-run',
)

const activeReport = computed<VettingReportView | null>(() =>
  props.state === 'stale' ? null : props.report,
)

const priorCritical = computed(() =>
  props.state === 'stale' && hasCriticalVettingSignal(props.report?.disclosure, props.report),
)

function inspectHttpDraft(rawUrl: string, serverSlug: string): { host: string | null; findings: VettingFindingView[] } {
  const findings: VettingFindingView[] = []
  let parsed: URL
  try {
    parsed = new URL(rawUrl)
  } catch {
    return { host: null, findings }
  }
  const host = parsed.hostname.toLowerCase().replace(/^\[|\]$/g, '')
  const target = `mcp:${serverSlug || 'server'}`
  if (parsed.protocol === 'http:') {
    findings.push({
      severity: 'Warning',
      kind: 'InsecureHttpTransport',
      target,
      detail: 'Uses unencrypted http:// transport.',
    })
  }
  const isMetadata = isCloudMetadataUrl(rawUrl)
  const isPrivate =
    host === 'localhost'
    || host === '::1'
    || /^127\./.test(host)
    || /^10\./.test(host)
    || /^192\.168\./.test(host)
    || /^172\.(1[6-9]|2\d|3[01])\./.test(host)
    || host.endsWith('.local')
  if (isMetadata) {
    findings.push({
      severity: 'Critical',
      kind: 'PrivateNetworkHost',
      target,
      detail: 'Points to a cloud metadata or link-local address.',
    })
  } else if (isPrivate) {
    findings.push({
      severity: 'Warning',
      kind: 'PrivateNetworkHost',
      target,
      detail: 'Targets a loopback or private network host.',
    })
  }
  return { host: parsed.host, findings }
}

const previewDisclosure = computed<CapabilityDisclosureView | null>(() => {
  if (props.state !== 'stale' && props.report?.disclosure) return props.report.disclosure

  if (props.transport === 'http') {
    const trimmedUrl = props.url.trim()
    if (!trimmedUrl) return null
    const { host, findings } = inspectHttpDraft(trimmedUrl, props.slug)
    const hasCritical = findings.some((f) => f.severity === 'Critical') || priorCritical.value
    const hasWarning = findings.some((f) => f.severity === 'Warning')
    return {
      riskLevel: hasCritical ? 'Critical' : hasWarning ? 'Medium' : 'Low',
      hasStdioCommands: false,
      hasExecutableFiles: false,
      hasCriticalFindings: hasCritical,
      hasHiddenUnicode: false,
      networkHosts: host ? [host] : [],
      requiredSecretKeys: [],
      executablePaths: [],
      mcpAppUiResources: [],
      mcpServers: [],
      skills: [],
      findings,
      warnings: [],
    }
  }

  if (!props.command.trim()) return null
  const nonEmptyRows = props.envRows.filter((r) => r.key.trim().length > 0)
  const secretEnvKeys = nonEmptyRows.filter((r) => r.isSecret).map((r) => r.key.trim())
  const plainEnv = nonEmptyRows
    .filter((r) => !r.isSecret)
    .map((r) => ({ key: r.key.trim(), value: r.value || null, isSecret: false, isSuspicious: false }))

  return {
    riskLevel: priorCritical.value ? 'Critical' : 'Medium',
    hasStdioCommands: true,
    hasExecutableFiles: false,
    hasCriticalFindings: priorCritical.value,
    hasHiddenUnicode: false,
    networkHosts: [],
    requiredSecretKeys: secretEnvKeys,
    executablePaths: [],
    mcpAppUiResources: [],
    mcpServers: [
      {
        slug: props.slug || 'server',
        name: props.name.trim() || props.slug || 'MCP server',
        transport: 'stdio',
        command: props.command.trim(),
        args: parseMcpArgs(props.argsText),
        url: null,
        authKind: props.authKind,
        authHeaderName: props.authKind === 'header' ? props.authHeaderName.trim() : null,
        networkHosts: [],
        secretEnvKeys,
        plainEnv,
        requiresAuthSecret: false,
        discoveredTools: [],
        findings: [],
      },
    ],
    skills: [],
    findings: [],
    warnings: [],
  }
})
</script>

<template>
  <div v-if="previewDisclosure" class="pt-1" data-mcp-vetting-section>
    <CapabilityDisclosurePanel
      v-model:acknowledged="acknowledged"
      :disclosure="previewDisclosure"
      :report="activeReport"
      :dry-run-state="state"
      :dry-run-error="error"
      :can-dry-run="canDryRun"
      :dry-run-label="dryRunLabel"
      @dry-run="emit('dryRun')"
    />
  </div>
</template>
