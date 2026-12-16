<script setup lang="ts">
import { ArrowRight, Check, ChevronDown, ChevronRight, Code2, Copy, ExternalLink, HelpCircle, Info, Pause, Play, Plug, Plus, RefreshCw, Search, Sparkles, Terminal, Trash2 } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, inject, useId } from 'vue'
import { RouterLink } from 'vue-router'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { Textarea } from '@/shared/ui/textarea'
import { authSummary, enabledToolCount, formatSyncTime, healthLabel, integrationsKey, safeDocsUrl, serverSubtitle, toolEffectLabel } from '../composables/useIntegrations'
import McpCatalogDialog from './McpCatalogDialog.vue'
import McpEnvEditor from './McpEnvEditor.vue'
import McpJsonImportDialog from './McpJsonImportDialog.vue'

const {
  mcpServers,
  mcpPending,
  mcpLoadError,
  mcpError,
  mcpErrorHint,
  guideOpen,
  lastSavedBanner,
  formOpen,
  editingSlug,
  selectedPresetId,
  selectedPresetDescription,
  visiblePresets,
  customSlugOpen,
  effectiveSlug,
  form,
  parsedArgsPreview,
  canSubmitMcp,
  isSavingMcp,
  isMcpBusy,
  confirmDelete,
  selectedCatalogEntry,
  catalogOpen,
  catalogSearchInput,
  catalogItems,
  catalogWarning,
  catalogPending,
  catalogError,
  toggleCatalog,
  submitCatalogSearch,
  openFromCatalog,
  jsonImporterOpen,
  jsonSnippet,
  jsonError,
  applyJsonSnippet,
  setTransport,
  applyPreset,
  openCreate,
  openWithMsLearn,
  openWithPlaywright,
  openEdit,
  toggleCustomizeSlug,
  addEnvRow,
  removeEnvRow,
  onEnvKeyInput,
  toggleEnvSecret,
  cancelForm,
  submitMcp,
  runSyncMcp,
  runToggleMcp,
  runToggleMcpTool,
  runToggleAllMcpTools,
  runReconnectMcp,
  runRemoveMcp,
  toggleToolsExpanded,
  isToolsExpanded,
} = inject(integrationsKey)!

const headingId = useId()
const mcpOAuthCallbackUrl = computed(() => `${window.location.origin}/api/oauth/mcp/callback`)
const { copy: copyCallbackUrl, copied: copiedCallback } = useClipboard({ copiedDuring: 2000 })

const confirmDeleteOpen = computed({
  get: () => confirmDelete.value !== null,
  set: (value: boolean) => {
    if (!value) confirmDelete.value = null
  },
})

const confirmDeleteDescription = computed(() =>
  confirmDelete.value
    ? `Remove ${confirmDelete.value.name} (${confirmDelete.value.slug}) and its stored credentials? Agents configured with its tools will no longer be offered them.`
    : '',
)
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-3">
    <div class="flex flex-wrap items-start justify-between gap-3">
      <div class="max-w-2xl">
        <h2 :id="headingId" class="text-base font-semibold">MCP servers</h2>
        <p class="text-sm text-muted-foreground">
          Connect remote Streamable HTTP MCP endpoints or run <code class="font-mono text-foreground">npx</code> / <code class="font-mono text-foreground">uvx</code> <code class="font-mono text-foreground">stdio</code> MCP packages inside an isolated microVM sandbox.
        </p>
        <button
          type="button"
          class="mt-1.5 inline-flex items-center gap-1.5 text-xs font-medium text-muted-foreground underline-offset-4 hover:text-foreground hover:underline"
          :aria-expanded="guideOpen"
          data-mcp-guide-toggle
          @click="guideOpen = !guideOpen"
        >
          <HelpCircle class="size-3.5" />
          {{ guideOpen ? 'Hide setup guide' : 'How to connect an MCP server' }}
        </button>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button type="button" variant="outline" data-mcp-catalog-toggle :aria-expanded="catalogOpen" @click="toggleCatalog">
          <Search class="size-4" />
          {{ catalogOpen ? 'Close catalog' : 'Browse catalog' }}
        </Button>
        <Button type="button" data-add-mcp :disabled="formOpen && editingSlug === null" @click="openCreate()">
          <Plus class="size-4" />
          Add MCP server
        </Button>
      </div>
    </div>

    <McpCatalogDialog
      v-model:search-input="catalogSearchInput"
      :open="catalogOpen"
      :items="catalogItems"
      :warning="catalogWarning"
      :pending="catalogPending"
      :error="catalogError"
      @close="catalogOpen = false"
      @submit="submitCatalogSearch"
      @install="openFromCatalog"
    />

    <!-- Collapsible setup guide -->
    <div v-if="guideOpen" data-mcp-guide class="rounded-2xl border bg-muted/30 px-4 py-3 text-xs leading-relaxed text-muted-foreground">
      <ol class="flex list-decimal flex-col gap-1.5 pl-4">
        <li>
          <span class="font-medium text-foreground">Remote HTTP or Sandboxed <code class="font-mono">stdio</code>:</span>
          Choose <span class="font-medium text-foreground">Remote HTTP</span> for hosted <code class="font-mono">https://</code> or LAN <code class="font-mono">http://</code> MCP servers, or <span class="font-medium text-foreground">Sandboxed command (stdio)</span> to run <code class="font-mono">npx</code>/<code class="font-mono">uvx</code> packages inside an isolated Firecracker microVM (or paste a standard <code class="font-mono">mcpServers</code> JSON block directly).
        </li>
        <li>
          <span class="font-medium text-foreground">Sealed credentials:</span>
          API tokens and environment variables are encrypted at rest and scrubbed automatically from agent output and logs.
        </li>
        <li>
          <span class="font-medium text-foreground">Enable on an agent:</span>
          Once saved, go to <RouterLink to="/admin/agents" class="font-medium text-foreground underline">Agents, Models &amp; Usage → Agents</RouterLink> and turn on tools under <span class="font-medium text-foreground">MCP: &lt;Server&gt;</span>. <code class="font-mono">Read</code> tools run automatically; <code class="font-mono">Write</code> and <code class="font-mono">Destructive</code> tools prompt for approval.
        </li>
      </ol>
    </div>

    <!-- Post-save next step callout -->
    <div
      v-if="lastSavedBanner"
      data-mcp-next-step
      class="flex flex-wrap items-center justify-between gap-3 rounded-2xl border border-primary/30 bg-primary/5 px-4 py-3 text-sm"
    >
      <div>
        <span class="font-semibold">Connected {{ lastSavedBanner.name }}</span>
        <span class="text-muted-foreground">
          ({{ lastSavedBanner.count }} tool{{ lastSavedBanner.count === 1 ? '' : 's' }} discovered). Next: choose which agents can use them.
        </span>
      </div>
      <div class="flex items-center gap-2">
        <Button as-child size="sm" variant="default">
          <RouterLink to="/admin/agents" data-mcp-go-agents>
            Go to Agents
            <ArrowRight class="size-3.5" />
          </RouterLink>
        </Button>
        <Button type="button" size="sm" variant="ghost" @click="lastSavedBanner = null">Dismiss</Button>
      </div>
    </div>

    <div v-if="mcpError" data-mcp-error role="alert" class="flex flex-col gap-1.5 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm text-destructive">
      <p class="font-semibold">{{ mcpError }}</p>
      <p v-if="mcpErrorHint" data-mcp-error-hint class="text-xs font-normal text-foreground">
        {{ mcpErrorHint }}
      </p>
      <a
        v-if="safeDocsUrl(selectedCatalogEntry)"
        :href="safeDocsUrl(selectedCatalogEntry)!"
        target="_blank"
        rel="noopener noreferrer"
        class="inline-flex w-fit items-center gap-1 text-xs font-medium text-foreground underline underline-offset-4"
      >
        Check server documentation
        <ExternalLink class="size-3" />
      </a>
    </div>
    <p v-else-if="mcpLoadError" data-mcp-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ mcpLoadError }}
    </p>

    <!-- Add / Edit form card -->
    <Card v-if="formOpen" data-mcp-form class="border-primary/40 shadow-soft">
      <CardHeader>
        <div class="flex flex-wrap items-start justify-between gap-2">
          <div>
            <CardTitle class="text-base">
              {{ editingSlug ? `Edit MCP server "${form.name || editingSlug}"` : 'Connect MCP server' }}
            </CardTitle>
            <CardDescription>
              Meshstead launches or tests the server and discovers its tools before saving.
            </CardDescription>
          </div>
          <Button
            type="button"
            size="sm"
            variant="outline"
            data-mcp-json-toggle
            @click="jsonImporterOpen = !jsonImporterOpen"
          >
            <Code2 class="size-3.5" />
            {{ jsonImporterOpen ? 'Hide JSON import' : 'Paste JSON config' }}
          </Button>
        </div>
      </CardHeader>
      <CardContent>
        <form class="flex flex-col gap-4" @submit.prevent="submitMcp">
          <!-- Catalog context banner -->
          <div
            v-if="selectedCatalogEntry"
            data-mcp-catalog-context
            class="flex flex-wrap items-center justify-between gap-2 rounded-xl border bg-muted/30 px-3.5 py-2.5 text-xs"
          >
            <p class="min-w-0 flex-1 text-muted-foreground">
              <span class="font-semibold text-foreground">{{ selectedCatalogEntry.name }}:</span>
              {{ selectedCatalogEntry.description }}
            </p>
            <a
              v-if="safeDocsUrl(selectedCatalogEntry)"
              :href="safeDocsUrl(selectedCatalogEntry)!"
              target="_blank"
              rel="noopener noreferrer"
              class="inline-flex items-center gap-1 font-medium text-foreground underline underline-offset-4"
              data-mcp-context-docs
            >
              View docs / README
              <ExternalLink class="size-3" />
            </a>
          </div>

          <McpJsonImportDialog
            v-model:snippet="jsonSnippet"
            :open="jsonImporterOpen"
            :error="jsonError"
            @close="jsonImporterOpen = false"
            @apply="applyJsonSnippet"
          />

          <!-- Transport mode switcher -->
          <div class="flex flex-wrap items-center gap-2">
            <Button
              type="button"
              size="sm"
              :variant="form.transport === 'http' ? 'default' : 'outline'"
              :disabled="editingSlug !== null"
              data-mcp-transport-http
              @click="setTransport('http')"
            >
              <Plug class="size-3.5" />
              Remote HTTP
            </Button>
            <Button
              type="button"
              size="sm"
              :variant="form.transport === 'stdio' ? 'default' : 'outline'"
              :disabled="editingSlug !== null"
              data-mcp-transport-stdio
              @click="setTransport('stdio')"
            >
              <Terminal class="size-3.5" />
              Sandboxed command (stdio)
            </Button>
          </div>

          <!-- Quick-start presets for selected transport (Add only) -->
          <div v-if="editingSlug === null" class="flex flex-col gap-2">
            <span class="text-xs font-medium text-muted-foreground">Start from a preset or example</span>
            <div class="flex flex-wrap gap-2">
              <Button
                v-for="preset in visiblePresets"
                :key="preset.id"
                type="button"
                size="sm"
                :variant="selectedPresetId === preset.id ? 'secondary' : 'outline'"
                :data-mcp-preset="preset.id"
                @click="applyPreset(preset)"
              >
                <span>{{ preset.label }}</span>
                <Badge variant="outline" class="ml-1 text-[10px]">{{ preset.badge }}</Badge>
              </Button>
            </div>
            <p v-if="selectedPresetDescription" class="text-xs text-muted-foreground">
              {{ selectedPresetDescription }}
            </p>
          </div>

          <!-- Common display name + HTTP vs Stdio fields -->
          <Field>
            <FieldLabel for="mcp-name">Display name</FieldLabel>
            <Input
              id="mcp-name"
              v-model="form.name"
              :placeholder="form.transport === 'stdio' ? 'e.g. Playwright Browser, Obsidian, Postgres' : 'e.g. Microsoft Learn, Linear'"
              data-mcp-name
            />
            <FieldDescription>Shown in Agents tool groups (MCP: &lt;Display name&gt;).</FieldDescription>
          </Field>

          <Field>
            <FieldLabel for="mcp-trust">Trust level</FieldLabel>
            <Select v-model="form.trust">
              <SelectTrigger id="mcp-trust" data-mcp-trust>
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="trusted">Trusted — follow tool read/write hints</SelectItem>
                <SelectItem value="untrusted">Untrusted — require human approval for every tool (including reads)</SelectItem>
              </SelectContent>
            </Select>
            <FieldDescription>
              Untrusted servers always require single-call human approval (never auto-approved by read hints, standing rules, or YOLO mode).
            </FieldDescription>
          </Field>

          <template v-if="form.transport === 'http'">
            <Field>
              <FieldLabel for="mcp-url">Endpoint URL</FieldLabel>
              <Input
                id="mcp-url"
                v-model="form.url"
                type="url"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="https://mcp.example.com/mcp"
                data-mcp-url
              />
              <FieldDescription>Streamable HTTP endpoint (https:// or local LAN http://).</FieldDescription>
            </Field>

            <FieldGroup class="grid gap-4 md:grid-cols-2">
              <Field>
                <FieldLabel for="mcp-auth-kind">Authentication</FieldLabel>
                <Select v-model="form.authKind">
                  <SelectTrigger id="mcp-auth-kind" data-mcp-auth-kind>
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
                <FieldLabel for="mcp-auth-header">Header name</FieldLabel>
                <Input
                  id="mcp-auth-header"
                  v-model="form.authHeaderName"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="X-API-Key"
                  data-mcp-header
                />
              </Field>
            </FieldGroup>

            <div v-if="form.authKind === 'oauth'" data-mcp-oauth-panel class="flex flex-col gap-3 rounded-xl border bg-muted/25 p-3.5 text-xs">
              <div class="flex flex-col gap-1">
                <span class="font-medium text-foreground">OAuth 2.1 callback URL</span>
                <div class="flex items-center gap-2">
                  <code data-mcp-oauth-callback class="min-w-0 flex-1 truncate rounded-md border bg-background px-2.5 py-1.5 font-mono text-[11px] text-foreground">
                    {{ mcpOAuthCallbackUrl }}
                  </code>
                  <Button
                    type="button"
                    size="sm"
                    variant="outline"
                    class="shrink-0"
                    data-mcp-oauth-copy-callback
                    @click="copyCallbackUrl(mcpOAuthCallbackUrl)"
                  >
                    <Check v-if="copiedCallback" class="size-3.5" />
                    <Copy v-else class="size-3.5" />
                    {{ copiedCallback ? 'Copied' : 'Copy' }}
                  </Button>
                </div>
                <p class="text-muted-foreground">
                  Metadata discovery and Dynamic Client Registration run automatically when saved. After saving, connect your account in
                  <RouterLink to="/settings/integrations?tab=connections" class="font-medium text-foreground underline underline-offset-4">
                    Connections
                  </RouterLink>
                  before syncing tools.
                </p>
              </div>

              <FieldGroup class="grid gap-3 md:grid-cols-2">
                <Field>
                  <FieldLabel for="mcp-oauth-client-id">Client ID (optional)</FieldLabel>
                  <Input
                    id="mcp-oauth-client-id"
                    v-model="form.oauthClientId"
                    autocorrect="off"
                    autocapitalize="none"
                    spellcheck="false"
                    placeholder="Leave blank for Dynamic Client Registration"
                    data-mcp-oauth-client-id
                  />
                </Field>
                <Field>
                  <FieldLabel for="mcp-oauth-scopes">Scopes (optional)</FieldLabel>
                  <Input
                    id="mcp-oauth-scopes"
                    v-model="form.oauthScopes"
                    autocorrect="off"
                    autocapitalize="none"
                    spellcheck="false"
                    placeholder="Auto-discovered if blank"
                    data-mcp-oauth-scopes
                  />
                </Field>
              </FieldGroup>

              <Field>
                <FieldLabel for="mcp-secret">Client secret (optional)</FieldLabel>
                <SecretInput
                  id="mcp-secret"
                  v-model="form.secret"
                  autocomplete="new-password"
                  :placeholder="editingSlug ? 'Leave blank to keep existing secret' : 'Only needed for confidential pre-registered clients'"
                  data-mcp-secret
                />
              </Field>
            </div>

            <Field v-else-if="form.authKind !== 'none'">
              <FieldLabel for="mcp-secret">Token / secret</FieldLabel>
              <SecretInput
                id="mcp-secret"
                v-model="form.secret"
                autocomplete="new-password"
                :placeholder="editingSlug ? 'Leave blank to keep existing secret' : 'Paste API token or header secret'"
                data-mcp-secret
              />
              <FieldDescription>
                {{ selectedCatalogEntry?.authHint ? `${selectedCatalogEntry.authHint} ` : '' }}Sealed at rest and automatically scrubbed from tool output and logs.
              </FieldDescription>
            </Field>
          </template>

          <template v-else>
            <div data-mcp-stdio-hint class="flex items-start gap-2.5 rounded-xl border bg-muted/30 px-3.5 py-2.5 text-xs text-muted-foreground">
              <Info class="mt-0.5 size-4 shrink-0 text-foreground" aria-hidden="true" />
              <div class="flex flex-col gap-0.5">
                <p>
                  Runs inside an isolated Firecracker microVM with HTTPS-only outbound network (no host disk or raw-TCP DB ports like Postgres/MySQL/Redis). Any persistent files created by the server live under <code class="font-mono font-semibold text-foreground">/workspace/...</code>. For local files or LAN databases, run a <span class="font-medium text-foreground">Remote HTTP</span> MCP container instead.
                </p>
                <p>First connect can take 15–60s while <code class="font-mono">npx</code> or <code class="font-mono">uvx</code> downloads the package.</p>
              </div>
            </div>

            <FieldGroup class="grid gap-4 md:grid-cols-2">
              <Field>
                <FieldLabel for="mcp-command">Command</FieldLabel>
                <Input
                  id="mcp-command"
                  v-model="form.command"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="npx or uvx"
                  class="font-mono"
                  data-mcp-command
                />
                <FieldDescription>Executable installed inside the sandbox image (<code class="font-mono">npx</code>, <code class="font-mono">uvx</code>, <code class="font-mono">node</code>, <code class="font-mono">python3</code>).</FieldDescription>
              </Field>

              <Field>
                <FieldLabel for="mcp-args">Arguments</FieldLabel>
                <Textarea
                  id="mcp-args"
                  v-model="form.argsText"
                  rows="3"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  class="font-mono text-xs"
                  placeholder="-y&#10;@playwright/mcp@latest"
                  data-mcp-args
                />
                <FieldDescription>Separate arguments with spaces or new lines. Wrap values with spaces in quotes.</FieldDescription>
                <div v-if="form.command.trim() || parsedArgsPreview.length" data-mcp-command-preview class="mt-1 flex flex-wrap items-center gap-1 text-[11px] text-muted-foreground">
                  <span>Command:</span>
                  <code v-if="form.command.trim()" class="rounded bg-muted px-1.5 py-0.5 font-mono text-foreground">{{ form.command.trim() }}</code>
                  <code v-for="(arg, i) in parsedArgsPreview" :key="i" class="rounded bg-muted px-1.5 py-0.5 font-mono text-foreground">{{ arg }}</code>
                </div>
              </Field>
            </FieldGroup>

            <McpEnvEditor
              :rows="form.envRows"
              @add="addEnvRow"
              @remove="removeEnvRow"
              @key-input="onEnvKeyInput"
              @toggle-secret="toggleEnvSecret"
            />
          </template>

          <!-- Auto-derived tool prefix -->
          <div class="flex flex-col gap-2 rounded-xl border bg-muted/20 px-3.5 py-2.5 text-xs">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div class="text-muted-foreground">
                Tool prefix:
                <code class="font-mono font-semibold text-foreground" data-mcp-effective-prefix>
                  mcp_{{ effectiveSlug || 'server' }}_*
                </code>
              </div>
              <button
                v-if="editingSlug === null"
                type="button"
                class="font-medium text-muted-foreground underline-offset-4 hover:text-foreground hover:underline"
                data-mcp-customize-slug
                @click="toggleCustomizeSlug"
              >
                {{ customSlugOpen ? 'Use auto prefix' : 'Customize prefix' }}
              </button>
            </div>
            <Field v-if="editingSlug === null && customSlugOpen" class="pt-1">
              <FieldLabel for="mcp-slug">Custom slug</FieldLabel>
              <Input
                id="mcp-slug"
                v-model="form.slug"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="lowercase_slug"
                data-mcp-slug
              />
              <FieldDescription>2–20 lowercase letters, digits, or underscores starting with a letter.</FieldDescription>
            </Field>
          </div>

          <div class="flex flex-wrap items-center justify-end gap-2">
            <Button type="button" variant="outline" :disabled="isSavingMcp" data-mcp-cancel @click="cancelForm">
              Cancel
            </Button>
            <Button type="submit" :disabled="!canSubmitMcp" data-mcp-save>
              {{ isSavingMcp ? 'Connecting & syncing…' : editingSlug ? 'Save & sync tools' : 'Connect & discover tools' }}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>

    <div v-if="mcpPending" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true">
      <Skeleton v-for="n in 2" :key="n" class="h-16 w-full" />
    </div>

    <Empty v-else-if="!mcpServers.length && !formOpen" class="rounded-2xl border border-solid bg-card px-6 py-10 shadow-soft">
      <EmptyHeader class="max-w-lg">
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Plug class="size-5" /></EmptyMedia>
        <EmptyTitle data-mcp-empty class="font-serif text-lg font-semibold text-foreground">No MCP servers connected yet</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">
          Connect any remote HTTP MCP server or run community <code class="font-mono text-foreground">npx</code>/<code class="font-mono text-foreground">uvx</code> packages inside an isolated microVM sandbox.
        </EmptyDescription>
      </EmptyHeader>
      <div class="mt-4 flex flex-wrap items-center justify-center gap-2">
        <Button type="button" data-add-mcp-empty @click="openCreate()">
          <Plus class="size-4" />
          Add MCP server
        </Button>
        <Button type="button" variant="outline" data-try-mslearn @click="openWithMsLearn">
          <Sparkles class="size-4" />
          Try Microsoft Learn (no key)
        </Button>
        <Button type="button" variant="outline" data-try-playwright @click="openWithPlaywright">
          <Terminal class="size-4" />
          Try Playwright (sandboxed)
        </Button>
        <Button type="button" variant="outline" data-try-json @click="openCreate(undefined, true)">
          <Code2 class="size-4" />
          Paste JSON config
        </Button>
      </div>
    </Empty>

    <div v-else class="flex flex-col gap-3">
      <Card v-for="server in mcpServers" :key="server.slug" :data-mcp-server="server.slug" class="shadow-soft">
        <CardHeader class="flex flex-col gap-3 pb-3 sm:flex-row sm:items-start sm:justify-between">
          <div class="min-w-0">
            <div class="flex flex-wrap items-center gap-2">
              <CardTitle class="text-base">{{ server.name }}</CardTitle>
              <Badge variant="outline" class="font-mono text-xs">{{ server.slug }}</Badge>
              <Badge variant="outline" :data-mcp-transport-badge="server.slug">
                {{ server.transport === 'stdio' ? 'Sandboxed stdio' : 'HTTP' }}
              </Badge>
              <Badge :variant="server.enabled ? 'secondary' : 'outline'" :data-mcp-status="server.slug">
                {{ server.enabled ? 'Active' : 'Paused' }}
              </Badge>
              <Badge
                v-if="server.trust === 'untrusted'"
                data-mcp-trust-badge="untrusted"
                variant="outline"
                class="border-status-warning/40 bg-status-warning/15 text-status-warning"
              >
                Untrusted · approval required
              </Badge>
              <Badge
                v-if="server.health && server.health.status !== 'healthy'"
                :data-mcp-health-badge="server.slug"
                variant="outline"
                :class="server.health.status === 'open'
                  ? 'border-destructive/40 bg-destructive/10 text-destructive'
                  : 'border-status-warning/40 bg-status-warning/15 text-status-warning'"
              >
                {{ healthLabel(server.health) }}
              </Badge>
              <Badge variant="outline">{{ authSummary(server) }}</Badge>
            </div>
            <p class="mt-1 truncate font-mono text-xs text-muted-foreground">{{ serverSubtitle(server) }}</p>
            <p class="mt-1 text-xs text-muted-foreground">
              Last synced: {{ formatSyncTime(server.lastSyncedAt) }} ·
              <template v-if="enabledToolCount(server) < server.tools.length">
                {{ enabledToolCount(server) }} / {{ server.tools.length }} tools active
              </template>
              <template v-else>
                {{ server.tools.length }} tool{{ server.tools.length === 1 ? '' : 's' }}
              </template>
            </p>
            <p v-if="server.lastSyncError" role="alert" class="mt-2 rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-1.5 text-xs font-medium text-destructive">
              Sync error: {{ server.lastSyncError }}
            </p>
            <p
              v-if="server.health && server.health.status !== 'healthy' && server.health.lastError"
              role="alert"
              class="mt-2 rounded-lg border border-status-warning/40 bg-status-warning/15 px-3 py-1.5 text-xs font-medium text-status-warning"
            >
              Connection {{ healthLabel(server.health).toLowerCase() }}: {{ server.health.lastError }}
              <span v-if="server.health.nextRetryAt"> (next retry {{ formatSyncTime(server.health.nextRetryAt) }})</span>
            </p>
          </div>

          <div class="flex flex-wrap items-center gap-2">
            <Button
              type="button"
              size="sm"
              variant="outline"
              :disabled="isMcpBusy"
              :data-mcp-sync="server.slug"
              @click="runSyncMcp(server.slug)"
            >
              <RefreshCw class="size-3.5" />
              Sync
            </Button>
            <Button
              v-if="server.health && server.health.status !== 'healthy'"
              type="button"
              size="sm"
              variant="outline"
              :disabled="isMcpBusy"
              :data-mcp-reconnect="server.slug"
              @click="runReconnectMcp(server.slug)"
            >
              Reconnect
            </Button>
            <Button
              type="button"
              size="sm"
              variant="outline"
              :disabled="isMcpBusy"
              :data-mcp-toggle="server.slug"
              @click="runToggleMcp(server)"
            >
              <Pause v-if="server.enabled" class="size-3.5" />
              <Play v-else class="size-3.5" />
              {{ server.enabled ? 'Pause' : 'Enable' }}
            </Button>
            <Button
              type="button"
              size="sm"
              variant="outline"
              :data-mcp-edit="server.slug"
              @click="openEdit(server)"
            >
              Edit
            </Button>
            <Button
              type="button"
              size="sm"
              variant="outline"
              class="text-destructive hover:bg-destructive/10"
              :disabled="isMcpBusy"
              :data-mcp-delete="server.slug"
              @click="confirmDelete = server"
            >
              <Trash2 class="size-3.5" />
              Remove
            </Button>
          </div>
        </CardHeader>

        <CardContent v-if="server.tools.length" class="border-t pt-3">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <button
              type="button"
              class="flex items-center gap-1.5 text-left text-xs font-medium text-muted-foreground hover:text-foreground"
              :data-mcp-tools-toggle="server.slug"
              @click="toggleToolsExpanded(server.slug)"
            >
              <ChevronDown v-if="isToolsExpanded(server.slug)" class="size-3.5" />
              <ChevronRight v-else class="size-3.5" />
              {{ isToolsExpanded(server.slug) ? 'Hide discovered tools' : `Show ${server.tools.length} discovered tool${server.tools.length === 1 ? '' : 's'}` }}
            </button>
            <div class="flex flex-wrap items-center gap-2">
              <template v-if="isToolsExpanded(server.slug)">
                <Button
                  type="button"
                  size="sm"
                  variant="ghost"
                  class="h-7 px-2 text-xs pointer-coarse:min-h-11"
                  :disabled="isMcpBusy || enabledToolCount(server) === server.tools.length"
                  :data-mcp-tools-enable-all="server.slug"
                  @click="runToggleAllMcpTools(server.slug, true)"
                >
                  Enable all
                </Button>
                <Button
                  type="button"
                  size="sm"
                  variant="ghost"
                  class="h-7 px-2 text-xs pointer-coarse:min-h-11"
                  :disabled="isMcpBusy || enabledToolCount(server) === 0"
                  :data-mcp-tools-disable-all="server.slug"
                  @click="runToggleAllMcpTools(server.slug, false)"
                >
                  Disable all
                </Button>
              </template>
              <RouterLink
                to="/admin/agents"
                class="inline-flex items-center gap-1 text-xs font-medium text-muted-foreground underline-offset-4 hover:text-foreground hover:underline"
              >
                Assign in Agents
                <ArrowRight class="size-3" />
              </RouterLink>
            </div>
          </div>

          <div v-if="isToolsExpanded(server.slug)" class="mt-3 flex flex-col divide-y rounded-xl border bg-muted/20">
            <div
              v-for="tool in server.tools"
              :key="tool.toolName"
              :class="['flex items-start justify-between gap-3 px-3 py-2 text-xs', tool.enabled === false ? 'opacity-60' : '']"
              :data-mcp-tool-row="`${server.slug}:${tool.remoteName}`"
            >
              <div class="flex min-w-0 flex-1 flex-col gap-1">
                <div class="flex flex-wrap items-center gap-2">
                  <span class="font-mono font-semibold text-foreground">{{ tool.toolName }}</span>
                  <Badge variant="outline" class="text-[11px]">{{ toolEffectLabel(tool, server) }}</Badge>
                  <span v-if="tool.remoteName !== tool.toolName" class="text-muted-foreground">({{ tool.remoteName }})</span>
                </div>
                <p v-if="tool.description" class="text-muted-foreground">{{ tool.description }}</p>
              </div>
              <Button
                type="button"
                role="switch"
                :aria-checked="tool.enabled !== false"
                size="sm"
                :variant="tool.enabled !== false ? 'secondary' : 'outline'"
                :disabled="isMcpBusy"
                class="min-h-9 shrink-0 pointer-coarse:min-h-11"
                :data-mcp-tool-toggle="`${server.slug}:${tool.remoteName}`"
                @click="runToggleMcpTool(server.slug, tool.remoteName, tool.enabled === false)"
              >
                {{ tool.enabled !== false ? 'Enabled' : 'Disabled' }}
              </Button>
            </div>
          </div>
        </CardContent>
      </Card>
    </div>

    <ConfirmDialog
      v-model:open="confirmDeleteOpen"
      title="Remove MCP server?"
      :description="confirmDeleteDescription"
      confirm-label="Remove"
      confirming-label="Removing…"
      variant="destructive"
      :busy="isMcpBusy"
      confirm-test-id="mcp-confirm-delete"
      @confirm="confirmDelete && runRemoveMcp(confirmDelete.slug)"
    />
  </section>
</template>
