<script setup lang="ts">
import { computed } from 'vue'
import CapabilityDisclosurePanel from '@/shared/components/CapabilityDisclosurePanel.vue'
import type { CapabilityDisclosureView, DryRunState, VettingReportView } from '@/shared/types/vetting'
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

const canDryRun = computed(() => {
  if (props.transport === 'stdio') return props.command.trim().length > 0
  return false
})

const hasDraftConfig = computed(() =>
  props.transport === 'stdio' ? props.command.trim().length > 0 : props.url.trim().length > 0,
)

const previewDisclosure = computed<CapabilityDisclosureView | null>(() => {
  if (props.report?.disclosure) return props.report.disclosure
  if (!hasDraftConfig.value || props.transport !== 'stdio') return null

  const nonEmptyRows = props.envRows.filter((r) => r.key.trim().length > 0)
  const secretEnvKeys = nonEmptyRows.filter((r) => r.isSecret).map((r) => r.key.trim())
  const plainEnv = nonEmptyRows
    .filter((r) => !r.isSecret)
    .map((r) => ({ key: r.key.trim(), value: r.value || null, isSecret: false, isSuspicious: false }))

  return {
    riskLevel: 'Medium',
    hasStdioCommands: true,
    hasExecutableFiles: false,
    hasCriticalFindings: false,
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
      :report="report"
      :dry-run-state="state"
      :dry-run-error="error"
      :can-dry-run="canDryRun"
      @dry-run="emit('dryRun')"
    />
  </div>
</template>
