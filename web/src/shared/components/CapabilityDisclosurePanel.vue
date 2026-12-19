<script setup lang="ts">
import { ChevronRight, ShieldAlert } from '@lucide/vue'
import { computed, useId } from 'vue'
import {
  formatExecutableFlags,
  hasCriticalVettingSignal,
  mergeDiscoveredTools,
  riskMeta,
  severityMeta,
  sortFindings,
  statusMeta,
  type CapabilityDisclosureView,
  type DryRunState,
  type VettingReportView,
} from '@/shared/types/vetting'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'

const props = withDefaults(defineProps<{
  disclosure?: CapabilityDisclosureView | null
  report?: VettingReportView | null
  dryRunState?: DryRunState
  dryRunError?: string | null
  canDryRun?: boolean
  showDryRunButton?: boolean
  dryRunLabel?: string
}>(), {
  disclosure: null,
  report: null,
  dryRunState: undefined,
  dryRunError: null,
  canDryRun: undefined,
  showDryRunButton: true,
  dryRunLabel: 'Run sandboxed dry-run',
})

const emit = defineEmits<{
  dryRun: []
}>()

const acknowledged = defineModel<boolean>('acknowledged', { default: false })
const ackId = useId()

const effectiveDisclosure = computed(() => props.report?.disclosure ?? props.disclosure ?? null)

const effectiveRisk = computed(() => {
  if (props.report?.canaryLeaked) return riskMeta('Critical')
  return riskMeta(effectiveDisclosure.value?.riskLevel ?? 'Low')
})

const sortedFindings = computed(() => {
  const source = props.report?.combinedFindings?.length
    ? props.report.combinedFindings
    : (effectiveDisclosure.value?.findings ?? [])
  return sortFindings(source)
})

const hasCritical = computed(() => hasCriticalVettingSignal(props.disclosure, props.report))

const stdioServers = computed(() =>
  (effectiveDisclosure.value?.mcpServers ?? []).filter((s) => s.transport === 'stdio'),
)

const executables = computed(() =>
  (effectiveDisclosure.value?.skills ?? []).flatMap((sk) => sk.executables),
)

const networkHosts = computed(() => effectiveDisclosure.value?.networkHosts ?? [])
const secretKeys = computed(() => effectiveDisclosure.value?.requiredSecretKeys ?? [])
const uiResources = computed(() => effectiveDisclosure.value?.mcpAppUiResources ?? [])

const canRunDryRun = computed(() =>
  props.canDryRun ?? Boolean(effectiveDisclosure.value?.hasStdioCommands || effectiveDisclosure.value?.hasExecutableFiles),
)

const effectiveDryRunState = computed<DryRunState>(() => {
  if (props.dryRunState) return props.dryRunState
  if (props.report?.dryRunExecuted) return 'completed'
  return 'idle'
})

const showDryRunStrip = computed(() =>
  props.showDryRunButton && (canRunDryRun.value || effectiveDryRunState.value !== 'idle' || Boolean(props.dryRunError)),
)

const probeStatus = computed(() =>
  props.report ? statusMeta(props.report.overallStatus, props.report.canaryLeaked) : null,
)

const discoveredTools = computed(() => mergeDiscoveredTools(props.report))

const executionTrace = computed(() => {
  if (!props.report) return ''
  const parts: string[] = []
  for (const p of props.report.executableProbes) {
    if (p.trace?.trim()) parts.push(`[${p.path} · ${p.runtime}]\n${p.trace.trim()}`)
  }
  for (const p of props.report.mcpProbes) {
    if (p.trace?.trim()) parts.push(`[mcp:${p.slug}]\n${p.trace.trim()}`)
  }
  return parts.join('\n\n')
})
</script>

<template>
  <div v-if="effectiveDisclosure" class="flex flex-col gap-3" data-capability-disclosure>
    <!-- Compact header line -->
    <div class="flex flex-wrap items-center gap-2 text-xs">
      <span
        data-disclosure-risk
        class="inline-flex items-center rounded-full border px-2 py-0.5 font-medium"
        :class="effectiveRisk.className"
      >
        {{ effectiveRisk.label }}
      </span>
      <span v-if="sortedFindings.length > 0" class="text-muted-foreground" data-disclosure-finding-count>
        {{ sortedFindings.length }} finding{{ sortedFindings.length === 1 ? '' : 's' }}
      </span>
    </div>

    <!-- Flat hairline-divided capability list (4 rows) -->
    <div class="divide-y divide-border/60 border-y border-border/60 text-xs">
      <!-- 1. Commands -->
      <div class="py-2.5">
        <details v-if="stdioServers.length > 0" class="group">
          <summary class="flex cursor-pointer list-none items-center justify-between gap-3 pointer-coarse:min-h-11">
            <span class="flex items-center gap-1.5 font-medium text-foreground">
              <ChevronRight class="size-3.5 text-muted-foreground transition-transform group-open:rotate-90" />
              Commands
            </span>
            <span class="truncate text-muted-foreground">
              {{ stdioServers.length }} stdio command{{ stdioServers.length === 1 ? '' : 's' }}
            </span>
          </summary>
          <ul class="mt-2 flex flex-col gap-2 pl-5">
            <li v-for="srv in stdioServers" :key="srv.slug" class="flex flex-col gap-0.5">
              <code class="break-all font-mono text-[11px] text-foreground">
                {{ [srv.command, ...srv.args].filter(Boolean).join(' ') }}
              </code>
              <span v-if="srv.plainEnv.length > 0" class="text-[11px] text-muted-foreground">
                Env: {{ srv.plainEnv.map((e) => e.key).join(', ') }}
              </span>
            </li>
          </ul>
        </details>
        <div v-else class="flex items-center justify-between gap-3">
          <span class="font-medium text-foreground">Commands</span>
          <span class="text-muted-foreground">None</span>
        </div>
      </div>

      <!-- 2. Executables -->
      <div class="py-2.5">
        <details v-if="executables.length > 0 || effectiveDisclosure.executablePaths.length > 0" class="group">
          <summary class="flex cursor-pointer list-none items-center justify-between gap-3 pointer-coarse:min-h-11">
            <span class="flex items-center gap-1.5 font-medium text-foreground">
              <ChevronRight class="size-3.5 text-muted-foreground transition-transform group-open:rotate-90" />
              Executables
            </span>
            <span class="text-muted-foreground">
              {{ effectiveDisclosure.executablePaths.length || executables.length }} file{{ (effectiveDisclosure.executablePaths.length || executables.length) === 1 ? '' : 's' }}
            </span>
          </summary>
          <ul class="mt-2 flex flex-col gap-1.5 pl-5">
            <li v-for="scan in executables" :key="scan.path" class="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-0.5">
              <code class="break-all font-mono text-[11px] text-foreground">{{ scan.path }}</code>
              <span class="text-[11px] text-muted-foreground">
                {{ [scan.runtime, ...formatExecutableFlags(scan)].filter(Boolean).join(' · ') }}
              </span>
            </li>
            <template v-if="executables.length === 0">
              <li v-for="path in effectiveDisclosure.executablePaths" :key="path">
                <code class="break-all font-mono text-[11px] text-foreground">{{ path }}</code>
              </li>
            </template>
          </ul>
        </details>
        <div v-else class="flex items-center justify-between gap-3">
          <span class="font-medium text-foreground">Executables</span>
          <span class="text-muted-foreground">None</span>
        </div>
      </div>

      <!-- 3. Network -->
      <div class="py-2.5">
        <details v-if="networkHosts.length > 0" class="group">
          <summary class="flex cursor-pointer list-none items-center justify-between gap-3 pointer-coarse:min-h-11">
            <span class="flex items-center gap-1.5 font-medium text-foreground">
              <ChevronRight class="size-3.5 text-muted-foreground transition-transform group-open:rotate-90" />
              Network
            </span>
            <span class="truncate text-muted-foreground">
              {{ networkHosts.length === 1 ? networkHosts[0] : `${networkHosts.length} hosts` }}
            </span>
          </summary>
          <ul class="mt-2 flex flex-col gap-1 pl-5">
            <li v-for="host in networkHosts" :key="host">
              <code class="break-all font-mono text-[11px] text-foreground">{{ host }}</code>
            </li>
          </ul>
        </details>
        <div v-else class="flex items-center justify-between gap-3">
          <span class="font-medium text-foreground">Network</span>
          <span class="text-muted-foreground">None</span>
        </div>
      </div>

      <!-- 4. Secrets & Apps -->
      <div class="py-2.5">
        <details v-if="secretKeys.length > 0 || uiResources.length > 0" class="group">
          <summary class="flex cursor-pointer list-none items-center justify-between gap-3 pointer-coarse:min-h-11">
            <span class="flex items-center gap-1.5 font-medium text-foreground">
              <ChevronRight class="size-3.5 text-muted-foreground transition-transform group-open:rotate-90" />
              Secrets &amp; Apps
            </span>
            <span class="text-muted-foreground">
              {{
                [
                  secretKeys.length > 0 ? `${secretKeys.length} secret${secretKeys.length === 1 ? '' : 's'}` : '',
                  uiResources.length > 0 ? `${uiResources.length} app${uiResources.length === 1 ? '' : 's'}` : '',
                ].filter(Boolean).join(' · ')
              }}
            </span>
          </summary>
          <ul class="mt-2 flex flex-col gap-1 pl-5">
            <li v-for="key in secretKeys" :key="`sec-${key}`" class="flex items-center justify-between gap-2">
              <code class="break-all font-mono text-[11px] text-foreground">{{ key }}</code>
              <span class="shrink-0 text-[11px] text-muted-foreground">Secret env</span>
            </li>
            <li v-for="uri in uiResources" :key="`ui-${uri}`" class="flex items-center justify-between gap-2">
              <code class="break-all font-mono text-[11px] text-foreground">{{ uri }}</code>
              <span class="shrink-0 text-[11px] text-muted-foreground">MCP App</span>
            </li>
          </ul>
        </details>
        <div v-else class="flex items-center justify-between gap-3">
          <span class="font-medium text-foreground">Secrets &amp; Apps</span>
          <span class="text-muted-foreground">None</span>
        </div>
      </div>
    </div>

    <!-- Findings list (only when findings exist) -->
    <ul v-if="sortedFindings.length > 0" class="divide-y divide-border/50 text-xs" data-disclosure-findings>
      <li v-for="(finding, idx) in sortedFindings" :key="`${finding.kind}-${finding.target}-${idx}`" class="flex flex-col gap-0.5 py-2" :data-finding-severity="finding.severity">
        <div class="flex flex-wrap items-center gap-1.5">
          <span class="size-1.5 shrink-0 rounded-full" :class="severityMeta(finding.severity).dotClass" aria-hidden="true" />
          <span class="font-medium" :class="severityMeta(finding.severity).textClass">{{ severityMeta(finding.severity).label }}</span>
          <code class="break-all font-mono text-[11px] text-foreground">{{ finding.target }}</code>
        </div>
        <p class="pl-3 text-muted-foreground">{{ finding.detail }}</p>
      </li>
    </ul>

    <!-- Sandboxed dry-run strip -->
    <div v-if="showDryRunStrip" class="flex flex-col gap-2 border-t border-border/60 pt-3" data-dry-run-section>
      <div class="flex flex-wrap items-center justify-between gap-2">
        <p class="min-w-0 flex-1 text-xs text-muted-foreground">
          Runs offline in a disposable sandbox with decoy secrets — real credentials are never sent.
        </p>
        <Button
          type="button"
          size="sm"
          variant="outline"
          class="min-h-11 shrink-0 sm:min-h-9 pointer-coarse:min-h-11"
          :disabled="effectiveDryRunState === 'running'"
          data-run-dry-run
          @click="emit('dryRun')"
        >
          {{ effectiveDryRunState === 'running' ? 'Checking…' : effectiveDryRunState === 'stale' ? 'Re-run dry-run' : dryRunLabel }}
        </Button>
      </div>

      <Skeleton v-if="effectiveDryRunState === 'running'" class="h-10 w-full rounded-lg" data-dry-run-loading />

      <p v-else-if="dryRunError" role="alert" data-dry-run-error class="text-xs font-medium text-destructive">
        {{ dryRunError }}
      </p>

      <p v-else-if="effectiveDryRunState === 'stale'" data-dry-run-stale class="text-xs font-medium text-status-warning">
        Configuration changed — re-run dry-run
      </p>

      <div v-else-if="effectiveDryRunState === 'completed' && report" class="flex flex-col gap-2 text-xs" data-dry-run-result>
        <div class="flex flex-wrap items-center gap-2">
          <span v-if="probeStatus" class="inline-flex items-center rounded-full px-2 py-0.5 font-medium" :class="probeStatus.className" data-dry-run-status>
            {{ probeStatus.label }}
          </span>
          <span class="text-muted-foreground">{{ report.elapsedMs }} ms</span>
          <span v-if="report.summary" class="text-muted-foreground">{{ report.summary }}</span>
        </div>

        <ul v-if="discoveredTools.length > 0" class="divide-y divide-border/50 border-y border-border/50" data-dry-run-tools>
          <li v-for="tool in discoveredTools" :key="tool.toolName" class="flex flex-wrap items-center justify-between gap-2 py-1.5">
            <code class="font-mono text-[11px] font-medium text-foreground">{{ tool.toolName }}</code>
            <span class="flex items-center gap-2 text-[11px] text-muted-foreground">
              <span v-if="tool.readOnlyHint">Read-only</span>
              <span v-if="tool.destructiveHint" class="text-destructive">Destructive</span>
              <span v-if="tool.uiResourceUri" class="text-foreground">MCP App</span>
            </span>
          </li>
        </ul>

        <details v-if="executionTrace" class="group" data-dry-run-trace>
          <summary class="flex cursor-pointer list-none items-center gap-1 font-medium text-muted-foreground hover:text-foreground pointer-coarse:min-h-11">
            <ChevronRight class="size-3.5 transition-transform group-open:rotate-90" />
            Execution trace
          </summary>
          <pre class="mt-1.5 max-h-40 overflow-auto rounded-lg bg-muted/40 p-2.5 font-mono text-[11px] break-words whitespace-pre-wrap text-foreground">{{ executionTrace }}</pre>
        </details>
      </div>
    </div>

    <!-- High-friction critical gate -->
    <div
      v-if="hasCritical"
      data-critical-gate
      class="flex items-start gap-2.5 rounded-lg border border-destructive/35 bg-destructive/10 px-3 py-2.5 text-xs text-destructive"
    >
      <Checkbox
        :id="ackId"
        :model-value="acknowledged"
        data-critical-ack
        class="mt-0.5 shrink-0"
        @update:model-value="(v) => { acknowledged = v === true }"
      />
      <Label :for="ackId" class="flex cursor-pointer items-start gap-1.5 font-medium leading-snug text-destructive">
        <ShieldAlert class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
        <span>I reviewed the critical security findings and still want to proceed.</span>
      </Label>
    </div>
  </div>
</template>
