<script setup lang="ts">
import { Check, Code2, Copy, ExternalLink, Info, Plug, Terminal } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, inject, shallowRef, useId, watch } from 'vue'
import { RouterLink } from 'vue-router'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import { integrationsKey, safeDocsUrl } from '../composables/useIntegrations'
import McpEnvEditor from './McpEnvEditor.vue'
import McpJsonImportDialog from './McpJsonImportDialog.vue'
import McpVettingSection from './McpVettingSection.vue'

const integrations = inject(integrationsKey)!
const form = computed(() => integrations.form)
const {
  mcpError, mcpErrorHint, formOpen, editingSlug, selectedPresetId, selectedPresetDescription,
  visiblePresets, customSlugOpen, effectiveSlug, parsedArgsPreview, canSubmitMcp,
  isSavingMcp, mcpVetReport, mcpVetError, mcpVetState, mcpCriticalAck, runVetMcp,
  selectedCatalogEntry, jsonImporterOpen, jsonSnippet, jsonError, applyJsonSnippet,
  setTransport, applyPreset, toggleCustomizeSlug, addEnvRow, removeEnvRow, onEnvKeyInput,
  toggleEnvSecret, cancelForm, submitMcp,
} = integrations

const idPrefix = useId()
const mcpOAuthCallbackUrl = computed(() => `${window.location.origin}/api/oauth/mcp/callback`)
const { copy: copyCallbackUrl, copied: copiedCallback } = useClipboard({ copiedDuring: 2000 })
const advancedOpen = shallowRef(false)

watch(formOpen, (open) => {
  if (!open) {
    advancedOpen.value = false
    return
  }
  advancedOpen.value =
    form.value.envRows.length > 0
    || form.value.oauthClientId.trim().length > 0
    || form.value.oauthScopes.trim().length > 0
})

watch(() => form.value.envRows.length, (len, prev) => {
  if (formOpen.value && len > 0 && prev === 0) advancedOpen.value = true
})

const dialogOpen = computed({
  get: () => formOpen.value,
  set: (v: boolean) => { if (!v && !isSavingMcp.value) cancelForm() },
})

const advancedBadgeText = computed(() => {
  const parts: string[] = []
  if (form.value.transport === 'stdio' && form.value.envRows.length > 0) parts.push(`${form.value.envRows.length} env`)
  if (form.value.transport === 'http' && form.value.authKind === 'oauth' && (form.value.oauthClientId.trim() || form.value.oauthScopes.trim())) {
    parts.push('OAuth overrides')
  }
  return parts.join(' · ')
})
</script>

<template>
  <Dialog v-model:open="dialogOpen">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-2xl" data-mcp-form>
      <DialogHeader>
        <div class="flex flex-wrap items-start justify-between gap-2 pr-6">
          <div>
            <DialogTitle>{{ editingSlug ? `Edit MCP server "${form.name || editingSlug}"` : 'Add MCP server' }}</DialogTitle>
            <DialogDescription>Meshstead tests the server and discovers its tools before saving.</DialogDescription>
          </div>
          <Button type="button" size="sm" variant="outline" class="pointer-coarse:min-h-11" data-mcp-json-toggle @click="jsonImporterOpen = !jsonImporterOpen">
            <Code2 class="size-3.5" />
            {{ jsonImporterOpen ? 'Hide JSON import' : 'Import JSON' }}
          </Button>
        </div>
      </DialogHeader>

      <form class="flex flex-col gap-4" @submit.prevent="submitMcp">
        <div v-if="mcpError" data-mcp-error role="alert" class="flex flex-col gap-1.5 rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm text-destructive">
          <p class="font-semibold">{{ mcpError }}</p>
          <p v-if="mcpErrorHint" data-mcp-error-hint class="text-xs font-normal text-foreground">{{ mcpErrorHint }}</p>
          <a v-if="safeDocsUrl(selectedCatalogEntry)" :href="safeDocsUrl(selectedCatalogEntry)!" target="_blank" rel="noopener noreferrer" class="inline-flex w-fit items-center gap-1 text-xs font-medium text-foreground underline underline-offset-4">
            Check server documentation
            <ExternalLink class="size-3" />
          </a>
        </div>

        <div v-if="selectedCatalogEntry" data-mcp-catalog-context class="flex flex-wrap items-center justify-between gap-2 rounded-xl border bg-muted/30 px-3.5 py-2.5 text-xs">
          <p class="min-w-0 flex-1 text-muted-foreground">
            <span class="font-semibold text-foreground">{{ selectedCatalogEntry.name }}:</span>
            {{ selectedCatalogEntry.description }}
          </p>
          <a v-if="safeDocsUrl(selectedCatalogEntry)" :href="safeDocsUrl(selectedCatalogEntry)!" target="_blank" rel="noopener noreferrer" class="inline-flex items-center gap-1 font-medium text-foreground underline underline-offset-4" data-mcp-context-docs>
            View docs / README
            <ExternalLink class="size-3" />
          </a>
        </div>

        <McpJsonImportDialog v-model:snippet="jsonSnippet" :open="jsonImporterOpen" :error="jsonError" @close="jsonImporterOpen = false" @apply="applyJsonSnippet" />

        <div class="flex flex-col gap-2">
          <span class="text-xs font-medium text-muted-foreground">Transport</span>
          <div class="flex flex-wrap items-center gap-2">
            <Button type="button" size="sm" class="pointer-coarse:min-h-11" :variant="form.transport === 'http' ? 'default' : 'outline'" :disabled="editingSlug !== null" data-mcp-transport-http @click="setTransport('http')">
              <Plug class="size-3.5" />
              Remote HTTP
            </Button>
            <Button type="button" size="sm" class="pointer-coarse:min-h-11" :variant="form.transport === 'stdio' ? 'default' : 'outline'" :disabled="editingSlug !== null" data-mcp-transport-stdio @click="setTransport('stdio')">
              <Terminal class="size-3.5" />
              Local command (stdio)
            </Button>
          </div>
        </div>

        <div v-if="editingSlug === null && visiblePresets.length" class="flex flex-col gap-2">
          <span class="text-xs font-medium text-muted-foreground">Quick-start presets</span>
          <div class="flex flex-wrap gap-2">
            <Button
              v-for="preset in visiblePresets"
              :key="preset.id"
              type="button"
              size="sm"
              class="pointer-coarse:min-h-11"
              :variant="selectedPresetId === preset.id ? 'secondary' : 'outline'"
              :data-mcp-preset="preset.id"
              @click="applyPreset(preset)"
            >
              <span>{{ preset.label }}</span>
              <Badge variant="outline" class="ml-1 text-[10px]">{{ preset.badge }}</Badge>
            </Button>
          </div>
          <p v-if="selectedPresetDescription" class="text-xs text-muted-foreground">{{ selectedPresetDescription }}</p>
        </div>

        <Field>
          <FieldLabel :for="`${idPrefix}-name`">Display name</FieldLabel>
          <Input :id="`${idPrefix}-name`" v-model="form.name" :placeholder="form.transport === 'stdio' ? 'e.g. Playwright Browser, GitHub' : 'e.g. Microsoft Learn, Linear'" data-mcp-name />
          <FieldDescription>Shown in Agents tool groups (MCP: &lt;Display name&gt;).</FieldDescription>
        </Field>

        <template v-if="form.transport === 'http'">
          <Field>
            <FieldLabel :for="`${idPrefix}-url`">Endpoint URL</FieldLabel>
            <Input :id="`${idPrefix}-url`" v-model="form.url" type="url" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="https://mcp.example.com/mcp" data-mcp-url />
            <FieldDescription>Streamable HTTP endpoint (https:// or local LAN http://).</FieldDescription>
          </Field>

          <FieldGroup class="grid gap-4 sm:grid-cols-2">
            <Field>
              <FieldLabel :for="`${idPrefix}-auth-kind`">Authentication</FieldLabel>
              <Select v-model="form.authKind">
                <SelectTrigger :id="`${idPrefix}-auth-kind`" data-mcp-auth-kind>
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="none">None (public or internal trust)</SelectItem>
                  <SelectItem value="bearer">Bearer token (Authorization: Bearer …)</SelectItem>
                  <SelectItem value="header">Custom header (e.g. X-API-Key)</SelectItem>
                  <SelectItem value="oauth">OAuth 2.1 (per-person)</SelectItem>
                </SelectContent>
              </Select>
            </Field>
            <Field v-if="form.authKind === 'header'">
              <FieldLabel :for="`${idPrefix}-auth-header`">Header name</FieldLabel>
              <Input :id="`${idPrefix}-auth-header`" v-model="form.authHeaderName" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="X-API-Key" data-mcp-header />
            </Field>
          </FieldGroup>

          <div v-if="form.authKind === 'oauth'" data-mcp-oauth-panel class="flex flex-col gap-1.5 rounded-xl border bg-muted/25 p-3.5 text-xs">
            <span class="font-medium text-foreground">OAuth 2.1 callback URL</span>
            <div class="flex items-center gap-2">
              <code data-mcp-oauth-callback class="min-w-0 flex-1 truncate rounded-md border bg-background px-2.5 py-1.5 font-mono text-[11px] text-foreground">{{ mcpOAuthCallbackUrl }}</code>
              <Button type="button" size="sm" variant="outline" class="shrink-0 pointer-coarse:min-h-11" data-mcp-oauth-copy-callback @click="copyCallbackUrl(mcpOAuthCallbackUrl)">
                <Check v-if="copiedCallback" class="size-3.5" />
                <Copy v-else class="size-3.5" />
                {{ copiedCallback ? 'Copied' : 'Copy' }}
              </Button>
            </div>
            <p class="text-muted-foreground">
              Dynamic Client Registration runs automatically on save. After saving, connect your account in
              <RouterLink to="/settings/integrations?tab=connections" class="font-medium text-foreground underline underline-offset-4">Connections</RouterLink>
              before syncing tools. Optional DCR overrides live under Advanced options.
            </p>
          </div>

          <Field v-else-if="form.authKind !== 'none'">
            <FieldLabel :for="`${idPrefix}-secret`">Token / secret</FieldLabel>
            <SecretInput :id="`${idPrefix}-secret`" v-model="form.secret" autocomplete="new-password" :placeholder="editingSlug ? 'Leave blank to keep existing secret' : 'Paste API token or header secret'" data-mcp-secret />
            <FieldDescription>
              {{ selectedCatalogEntry?.authHint ? `${selectedCatalogEntry.authHint} ` : '' }}Sealed at rest and scrubbed from tool output and logs.
            </FieldDescription>
          </Field>
        </template>

        <template v-else>
          <div data-mcp-stdio-hint class="flex items-start gap-2.5 rounded-xl border bg-muted/30 px-3.5 py-2.5 text-xs text-muted-foreground">
            <Info class="mt-0.5 size-4 shrink-0 text-foreground" aria-hidden="true" />
            <p>
              Runs inside an isolated Firecracker microVM with HTTPS-only egress and persistent storage under <code class="font-mono font-semibold text-foreground">/workspace/...</code>. For LAN databases or host files, use <span class="font-medium text-foreground">Remote HTTP</span> instead.
            </p>
          </div>

          <FieldGroup class="grid gap-4 sm:grid-cols-2">
            <Field>
              <FieldLabel :for="`${idPrefix}-command`">Command</FieldLabel>
              <Input :id="`${idPrefix}-command`" v-model="form.command" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="npx or uvx" class="font-mono" data-mcp-command />
              <FieldDescription>Executable in the sandbox (<code class="font-mono">npx</code>, <code class="font-mono">uvx</code>, <code class="font-mono">node</code>, <code class="font-mono">python3</code>).</FieldDescription>
            </Field>
            <Field>
              <FieldLabel :for="`${idPrefix}-args`">Arguments</FieldLabel>
              <Textarea :id="`${idPrefix}-args`" v-model="form.argsText" rows="3" autocorrect="off" autocapitalize="off" spellcheck="false" class="font-mono text-xs" placeholder="-y&#10;@playwright/mcp@0.0.88" data-mcp-args />
              <FieldDescription>Space- or newline-separated arguments. Quote values with spaces.</FieldDescription>
              <div v-if="form.command.trim() || parsedArgsPreview.length" data-mcp-command-preview class="mt-1 flex flex-wrap items-center gap-1 text-[11px] text-muted-foreground">
                <span>Command:</span>
                <code v-if="form.command.trim()" class="rounded bg-muted px-1.5 py-0.5 font-mono text-foreground">{{ form.command.trim() }}</code>
                <code v-for="(arg, i) in parsedArgsPreview" :key="i" class="rounded bg-muted px-1.5 py-0.5 font-mono text-foreground">{{ arg }}</code>
              </div>
            </Field>
          </FieldGroup>
        </template>

        <Field>
          <FieldLabel :for="`${idPrefix}-trust`">Trust level</FieldLabel>
          <Select v-model="form.trust">
            <SelectTrigger :id="`${idPrefix}-trust`" data-mcp-trust>
              <SelectValue placeholder="Select trust level…" />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="untrusted">Untrusted — require approval for every tool (recommended for third-party servers)</SelectItem>
              <SelectItem value="trusted">Trusted — follow tool read/write hints</SelectItem>
            </SelectContent>
          </Select>
          <FieldDescription>
            Choose whether to trust this server's tool hints. Untrusted servers always require single-call approval (never auto-approved).
          </FieldDescription>
          <p v-if="form.trust === 'trusted'" data-mcp-trust-downgrade-note class="text-xs text-muted-foreground">
            Tools reporting <code class="font-mono">destructiveHint: true</code> whose names lack a destructive verb are downgraded to
            <span class="font-medium text-foreground">Write</span> (standing approvals allowed) and highlighted on the server card.
          </p>
        </Field>

        <details
          data-mcp-advanced
          :open="advancedOpen"
          class="rounded-xl border border-border/70 bg-muted/20 px-3.5 py-2.5"
          @toggle="advancedOpen = ($event.target as HTMLDetailsElement).open"
        >
          <summary class="flex cursor-pointer list-none items-center justify-between gap-2 text-xs font-medium text-foreground pointer-coarse:min-h-11">
            <span>Advanced options</span>
            <span class="text-[11px] font-normal text-muted-foreground">{{ advancedBadgeText || 'Slug, OAuth overrides, env' }}</span>
          </summary>

          <div class="mt-3 flex flex-col gap-4 border-t border-border/60 pt-3">
            <template v-if="form.transport === 'http' && form.authKind === 'oauth'">
              <FieldGroup class="grid gap-3 sm:grid-cols-2">
                <Field>
                  <FieldLabel :for="`${idPrefix}-oauth-client-id`">Client ID (optional)</FieldLabel>
                  <Input :id="`${idPrefix}-oauth-client-id`" v-model="form.oauthClientId" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="Auto via Dynamic Client Registration" data-mcp-oauth-client-id />
                </Field>
                <Field>
                  <FieldLabel :for="`${idPrefix}-oauth-scopes`">Scopes (optional)</FieldLabel>
                  <Input :id="`${idPrefix}-oauth-scopes`" v-model="form.oauthScopes" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="Auto-discovered if blank" data-mcp-oauth-scopes />
                </Field>
              </FieldGroup>
              <Field>
                <FieldLabel :for="`${idPrefix}-oauth-secret`">Client secret (optional)</FieldLabel>
                <SecretInput :id="`${idPrefix}-oauth-secret`" v-model="form.secret" autocomplete="new-password" :placeholder="editingSlug ? 'Leave blank to keep existing secret' : 'Only for pre-registered confidential clients'" data-mcp-secret />
              </Field>
            </template>

            <McpEnvEditor v-if="form.transport === 'stdio'" :rows="form.envRows" @add="addEnvRow" @remove="removeEnvRow" @key-input="onEnvKeyInput" @toggle-secret="toggleEnvSecret" />

            <div class="flex flex-col gap-2 rounded-lg border bg-background/60 px-3 py-2 text-xs">
              <div class="flex flex-wrap items-center justify-between gap-2">
                <div class="text-muted-foreground">
                  Tool prefix:
                  <code class="font-mono font-semibold text-foreground" data-mcp-effective-prefix>mcp_{{ effectiveSlug || 'server' }}_*</code>
                </div>
                <button v-if="editingSlug === null" type="button" class="font-medium text-muted-foreground underline-offset-4 hover:text-foreground hover:underline pointer-coarse:min-h-11" data-mcp-customize-slug @click="toggleCustomizeSlug">
                  {{ customSlugOpen ? 'Use auto prefix' : 'Customize prefix' }}
                </button>
              </div>
              <Field v-if="editingSlug === null && customSlugOpen" class="pt-1">
                <FieldLabel :for="`${idPrefix}-slug`">Custom slug</FieldLabel>
                <Input :id="`${idPrefix}-slug`" v-model="form.slug" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="lowercase_slug" data-mcp-slug />
                <FieldDescription>2–20 lowercase letters, digits, or underscores starting with a letter.</FieldDescription>
              </Field>
            </div>
          </div>
        </details>

        <McpVettingSection
          v-model:acknowledged="mcpCriticalAck"
          :transport="form.transport"
          :name="form.name"
          :slug="effectiveSlug"
          :command="form.command"
          :args-text="form.argsText"
          :url="form.url"
          :auth-kind="form.authKind"
          :auth-header-name="form.authHeaderName"
          :env-rows="form.envRows"
          :report="mcpVetReport"
          :state="mcpVetState"
          :error="mcpVetError"
          @dry-run="runVetMcp"
        />

        <DialogFooter class="gap-2 pt-1">
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="isSavingMcp" data-mcp-cancel @click="cancelForm">Cancel</Button>
          <Button type="submit" class="pointer-coarse:min-h-11" :disabled="!canSubmitMcp" data-mcp-save>
            {{ isSavingMcp ? 'Connecting & syncing…' : editingSlug ? 'Save & sync tools' : 'Connect & discover tools' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
