<script setup lang="ts">
import { AlertTriangle, ShieldAlert } from '@lucide/vue'
import { computed, useId } from 'vue'
import CapabilityDisclosurePanel from '@/shared/components/CapabilityDisclosurePanel.vue'
import type { CapabilityDisclosureView, DryRunState, VettingReportView } from '@/shared/types/vetting'
import { Badge } from '@/shared/ui/badge'
import { Checkbox } from '@/shared/ui/checkbox'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { ExtensionPackPreviewView } from '../extensionPacksApi'

const props = defineProps<{
  preview: ExtensionPackPreviewView
  hasConflicts: boolean
  serverSecrets: Record<string, string>
  serverEnvSecrets: Record<string, Record<string, string>>
  vetReport: VettingReportView | null
  vetting: boolean
  vetError: string | null
}>()

const emit = defineEmits<{
  dryRun: []
  updateSecret: [slug: string, value: string]
  updateEnvSecret: [slug: string, key: string, value: string]
}>()

const trust = defineModel<'untrusted' | 'trusted'>('trust', { required: true })
const allAgents = defineModel<boolean>('allAgents', { required: true })
const acknowledged = defineModel<boolean>('acknowledged', { required: true })

const trustId = useId()
const allAgentsId = useId()

const fallbackDisclosure = computed<CapabilityDisclosureView | null>(() => {
  const p = props.preview
  if (p.disclosure) return p.disclosure
  return {
    riskLevel: p.capabilities.riskLevel ?? (p.capabilities.hasHiddenUnicode ? 'Critical' : p.capabilities.hasSkillScripts || p.capabilities.hasStdioCommands ? 'Medium' : 'Low'),
    hasStdioCommands: p.capabilities.hasStdioCommands,
    hasExecutableFiles: p.capabilities.hasSkillScripts,
    hasCriticalFindings: Boolean(p.capabilities.hasHiddenUnicode),
    hasHiddenUnicode: Boolean(p.capabilities.hasHiddenUnicode),
    networkHosts: p.capabilities.networkHosts,
    requiredSecretKeys: p.capabilities.requiredSecretKeys,
    executablePaths: p.capabilities.scriptPaths,
    mcpAppUiResources: [],
    mcpServers: p.mcpServers.map((s) => ({
      slug: s.slug,
      name: s.name,
      transport: s.transport,
      command: s.command,
      args: s.args,
      url: s.url,
      authKind: s.authKind,
      authHeaderName: s.authHeaderName,
      networkHosts: s.url ? [safeHost(s.url)] : [],
      secretEnvKeys: s.secretEnvKeys,
      plainEnv: s.plainEnv.map((e) => ({ ...e, isSuspicious: false })),
      requiresAuthSecret: s.requiresAuthSecret,
      discoveredTools: [],
      findings: [],
    })),
    skills: p.skills.map((sk) => ({
      name: sk.name,
      description: sk.description,
      fileCount: sk.fileCount,
      executableCount: sk.scriptPaths.length,
      executables: [],
      findings: [],
    })),
    findings: [],
    warnings: p.warnings,
  }
})

const dryRunState = computed<DryRunState>(() => {
  if (props.vetting) return 'running'
  if (props.vetReport?.dryRunExecuted) return 'completed'
  return 'idle'
})

const hasSecretFields = computed(() =>
  props.preview.mcpServers.some((s) => s.requiresAuthSecret || s.secretEnvKeys.length > 0),
)

function safeHost(url: string): string {
  try {
    return new URL(url).host
  } catch {
    return url
  }
}

function getServerSecret(slug: string): string {
  return props.serverSecrets[slug] ?? ''
}

function getServerEnvSecret(slug: string, key: string): string {
  return props.serverEnvSecrets[slug]?.[key] ?? ''
}
</script>

<template>
  <div class="flex flex-col gap-4" data-ext-preview>
    <!-- Concise pack identity header -->
    <div class="flex flex-col gap-1">
      <div class="flex flex-wrap items-center gap-2">
        <span class="font-medium text-foreground">{{ preview.name }}</span>
        <span class="text-xs text-muted-foreground">v{{ preview.version }} · {{ preview.category }}</span>
      </div>
      <p class="text-sm text-muted-foreground">{{ preview.description }}</p>
    </div>

    <div
      v-if="hasConflicts"
      role="alert"
      class="flex items-start gap-2 rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-medium text-destructive"
    >
      <ShieldAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      <span>
        Conflicts detected:
        {{ preview.packAlreadyInstalled ? `pack "${preview.slug}" is already installed.` : 'one or more MCP slugs or library skill names already exist.' }}
        Remove conflicting items before installing.
      </span>
    </div>

    <!-- Capability disclosure & sandboxed dry-run -->
    <CapabilityDisclosurePanel
      v-model:acknowledged="acknowledged"
      :disclosure="fallbackDisclosure"
      :report="vetReport"
      :dry-run-state="dryRunState"
      :dry-run-error="vetError"
      @dry-run="emit('dryRun')"
    />

    <!-- Non-structured warnings (if disclosure didn't already list findings) -->
    <div
      v-if="preview.warnings.length > 0 && !(fallbackDisclosure?.findings.length)"
      class="flex flex-col gap-1 text-xs text-status-warning"
    >
      <div v-for="(w, idx) in preview.warnings" :key="idx" class="flex items-start gap-1.5">
        <AlertTriangle class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
        <span>{{ w }}</span>
      </div>
    </div>

    <!-- Included items summary (flat hairline list) -->
    <div v-if="preview.mcpServers.some((s) => s.alreadyExists) || preview.skills.some((sk) => sk.alreadyExists)" class="divide-y divide-border/60 border-y border-border/60 text-xs">
      <div v-for="srv in preview.mcpServers.filter((s) => s.alreadyExists)" :key="`srv-${srv.slug}`" class="flex items-center justify-between py-2">
        <span class="font-mono text-foreground">{{ srv.name }} ({{ srv.slug }})</span>
        <Badge variant="destructive">Slug in use</Badge>
      </div>
      <div v-for="sk in preview.skills.filter((s) => s.alreadyExists)" :key="`sk-${sk.name}`" class="flex items-center justify-between py-2">
        <span class="font-mono text-foreground">{{ sk.name }}</span>
        <Badge variant="destructive">Name in use</Badge>
      </div>
    </div>

    <!-- Required credentials (sent only on Install, never during dry-run) -->
    <div v-if="hasSecretFields" class="flex flex-col gap-3 border-t border-border/60 pt-3">
      <h3 class="text-xs font-semibold text-foreground">Credentials (sealed on install)</h3>
      <template v-for="srv in preview.mcpServers" :key="srv.slug">
        <div v-if="srv.requiresAuthSecret" class="flex flex-col gap-1">
          <Label :for="`${trustId}-tok-${srv.slug}`" class="text-xs">
            {{ srv.name }} · {{ srv.authHeaderName ? `${srv.authHeaderName} token` : 'Bearer token' }} (required)
          </Label>
          <SecretInput
            :id="`${trustId}-tok-${srv.slug}`"
            :model-value="getServerSecret(srv.slug)"
            placeholder="Sealed via SecretBox"
            :data-ext-secret="srv.slug"
            @update:model-value="emit('updateSecret', srv.slug, String($event))"
          />
        </div>
        <div v-for="envKey in srv.secretEnvKeys" :key="`${srv.slug}-${envKey}`" class="flex flex-col gap-1">
          <Label :for="`${trustId}-env-${srv.slug}-${envKey}`" class="font-mono text-xs">
            {{ srv.name }} · {{ envKey }} (required)
          </Label>
          <SecretInput
            :id="`${trustId}-env-${srv.slug}-${envKey}`"
            :model-value="getServerEnvSecret(srv.slug, envKey)"
            placeholder="Sealed via SecretBox"
            :data-ext-env-secret="`${srv.slug}:${envKey}`"
            @update:model-value="emit('updateEnvSecret', srv.slug, envKey, String($event))"
          />
        </div>
      </template>
    </div>

    <!-- Trust & sharing policy -->
    <div class="grid gap-3 border-t border-border/60 pt-3 sm:grid-cols-2">
      <div class="flex flex-col gap-1.5">
        <Label :for="trustId" class="text-xs font-medium">MCP tool trust policy</Label>
        <Select v-model="trust">
          <SelectTrigger :id="trustId" data-ext-trust><SelectValue /></SelectTrigger>
          <SelectContent>
            <SelectItem value="untrusted">Untrusted (approve every call)</SelectItem>
            <SelectItem value="trusted">Trusted (respect tool annotations)</SelectItem>
          </SelectContent>
        </Select>
      </div>
      <div v-if="preview.skills.length > 0" class="flex min-h-11 items-center gap-2 sm:pt-5">
        <Checkbox :id="allAgentsId" v-model="allAgents" />
        <Label :for="allAgentsId" class="cursor-pointer text-sm font-normal">Share bundled skills with all agents</Label>
      </div>
    </div>
  </div>
</template>
