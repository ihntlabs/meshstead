<script setup lang="ts">
import { ArrowRight, ChevronDown, ChevronRight, HelpCircle, Pause, Play, Plug, Plus, RefreshCw, Sparkles, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, ref } from 'vue'
import { RouterLink } from 'vue-router'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  deleteMcpServer,
  listMcpServers,
  listPlugins,
  saveMcpServer,
  setMcpServerEnabled,
  setPluginEnabled,
  syncMcpServer,
  type McpServerView,
  type McpToolView,
  type PluginListing,
} from '../integrationsApi'
import { mcpPresets, slugifyMcpName, type McpPreset } from '../mcpPresets'
import AdminPage from '../components/AdminPage.vue'

const queryClient = useQueryClient()

const pluginsQuery = useQuery({ queryKey: keys.plugins.all(), queryFn: listPlugins })
const mcpQuery = useQuery({ queryKey: keys.mcp.all(), queryFn: listMcpServers })

const plugins = computed(() => pluginsQuery.data.value ?? [])
const mcpServers = computed(() => mcpQuery.data.value ?? [])

const pluginError = ref<string | null>(null)
const mcpError = ref<string | null>(null)
const guideOpen = ref(false)
const lastSavedBanner = ref<{ name: string; count: number } | null>(null)

const formOpen = ref(false)
const editingSlug = ref<string | null>(null)
const selectedPresetId = ref<string | null>(null)
const customSlugOpen = ref(false)
const form = reactive({
  slug: '',
  name: '',
  url: '',
  authKind: 'none' as 'none' | 'bearer' | 'header',
  authHeaderName: 'X-API-Key',
  secret: '',
  enabled: true,
})

const expandedTools = reactive(new Set<string>())
const confirmDelete = ref<McpServerView | null>(null)

function messageOf(err: unknown, fallback: string) {
  return err instanceof ApiError ? err.message : fallback
}

const existingSlugs = computed(() => mcpServers.value.map((s) => s.slug))

const selectedPreset = computed(() => mcpPresets.find((p) => p.id === selectedPresetId.value) ?? null)

const effectiveSlug = computed(() => {
  if (editingSlug.value !== null) return editingSlug.value
  if (customSlugOpen.value && form.slug.trim() !== '') return slugifyMcpName(form.slug)
  if (selectedPreset.value?.slug && form.name.trim() === selectedPreset.value.name) return selectedPreset.value.slug
  return slugifyMcpName(form.name, existingSlugs.value)
})

function resetForm() {
  editingSlug.value = null
  selectedPresetId.value = null
  customSlugOpen.value = false
  form.slug = ''
  form.name = ''
  form.url = ''
  form.authKind = 'none'
  form.authHeaderName = 'X-API-Key'
  form.secret = ''
  form.enabled = true
  mcpError.value = null
}

function applyPreset(preset: McpPreset) {
  selectedPresetId.value = preset.id
  customSlugOpen.value = false
  form.name = preset.name
  form.slug = preset.slug
  form.url = preset.url
  form.authKind = preset.authKind
  form.authHeaderName = preset.authHeaderName ?? 'X-API-Key'
  form.secret = ''
  mcpError.value = null
}

function openCreate(preset?: McpPreset) {
  resetForm()
  if (preset) applyPreset(preset)
  formOpen.value = true
}

function openWithMsLearn() {
  const mslearn = mcpPresets.find((p) => p.id === 'mslearn')
  openCreate(mslearn)
}

function openEdit(server: McpServerView) {
  editingSlug.value = server.slug
  selectedPresetId.value = null
  customSlugOpen.value = false
  form.slug = server.slug
  form.name = server.name
  form.url = server.url
  form.authKind = server.authKind
  form.authHeaderName = server.authHeaderName ?? 'X-API-Key'
  form.secret = ''
  form.enabled = server.enabled
  mcpError.value = null
  formOpen.value = true
}

function toggleCustomizeSlug() {
  if (!customSlugOpen.value) {
    form.slug = effectiveSlug.value
    customSlugOpen.value = true
  } else {
    customSlugOpen.value = false
    form.slug = ''
  }
}

function cancelForm() {
  formOpen.value = false
  resetForm()
}

function toggleToolsExpanded(slug: string) {
  if (expandedTools.has(slug)) expandedTools.delete(slug)
  else expandedTools.add(slug)
}

async function invalidateIntegrationDependents() {
  await Promise.all([
    queryClient.invalidateQueries({ queryKey: keys.plugins.root() }),
    queryClient.invalidateQueries({ queryKey: keys.mcp.root() }),
    queryClient.invalidateQueries({ queryKey: keys.tools.root() }),
    queryClient.invalidateQueries({ queryKey: keys.connections.root() }),
    queryClient.invalidateQueries({ queryKey: keys.network.root() }),
  ])
}

const togglePlugin = useMutation({
  mutationFn: (plugin: PluginListing) => setPluginEnabled(plugin.id, !plugin.enabled),
  onMutate: () => {
    pluginError.value = null
  },
  onSuccess: async (updated) => {
    await invalidateIntegrationDependents()
    toast.success(`${updated.name} ${updated.enabled ? 'enabled' : 'disabled'}.`)
  },
  onError: (err) => {
    pluginError.value = messageOf(err, 'Could not update plugin setting.')
  },
})

const saveMcp = useMutation({
  mutationFn: () => {
    const slug = effectiveSlug.value
    return saveMcpServer(slug, {
      name: form.name.trim(),
      url: form.url.trim(),
      authKind: form.authKind,
      authHeaderName: form.authKind === 'header' ? form.authHeaderName.trim() : null,
      secret: form.authKind !== 'none' && form.secret !== '' ? form.secret : null,
      enabled: form.enabled,
    })
  },
  onMutate: () => {
    mcpError.value = null
  },
  onSuccess: async (saved) => {
    await invalidateIntegrationDependents()
    expandedTools.add(saved.slug)
    lastSavedBanner.value = { name: saved.name, count: saved.tools.length }
    toast.success(`Saved "${saved.name}" (${saved.tools.length} tool${saved.tools.length === 1 ? '' : 's'} discovered).`)
    formOpen.value = false
    resetForm()
  },
  onError: (err) => {
    mcpError.value = messageOf(err, 'Could not save MCP server.')
  },
})

const syncMcp = useMutation({
  mutationFn: (slug: string) => syncMcpServer(slug),
  onMutate: () => {
    mcpError.value = null
  },
  onSuccess: async (synced) => {
    await invalidateIntegrationDependents()
    toast.success(`Synced "${synced.name}": ${synced.tools.length} tool${synced.tools.length === 1 ? '' : 's'}.`)
  },
  onError: async (err) => {
    await queryClient.invalidateQueries({ queryKey: keys.mcp.root() })
    mcpError.value = messageOf(err, 'Could not sync tools from MCP server.')
  },
})

const toggleMcp = useMutation({
  mutationFn: (server: McpServerView) => setMcpServerEnabled(server.slug, !server.enabled),
  onMutate: () => {
    mcpError.value = null
  },
  onSuccess: async (updated) => {
    await invalidateIntegrationDependents()
    toast.success(`${updated.name} ${updated.enabled ? 'enabled' : 'paused'}.`)
  },
  onError: (err) => {
    mcpError.value = messageOf(err, 'Could not update MCP server.')
  },
})

const removeMcp = useMutation({
  mutationFn: (slug: string) => deleteMcpServer(slug),
  onMutate: () => {
    mcpError.value = null
  },
  onSuccess: async () => {
    const name = confirmDelete.value?.name ?? 'MCP server'
    confirmDelete.value = null
    await invalidateIntegrationDependents()
    toast.success(`Removed "${name}".`)
  },
  onError: (err) => {
    confirmDelete.value = null
    mcpError.value = messageOf(err, 'Could not remove MCP server.')
  },
})

const pluginsPending = computed(() => pluginsQuery.isPending.value)
const pluginsLoadError = computed(() => (pluginsQuery.error.value ? messageOf(pluginsQuery.error.value, 'Could not load built-in plugins.') : null))
const mcpPending = computed(() => mcpQuery.isPending.value)
const mcpLoadError = computed(() => (mcpQuery.error.value ? messageOf(mcpQuery.error.value, 'Could not load MCP servers.') : null))
const isTogglingPlugin = computed(() => togglePlugin.isPending.value)
const isSavingMcp = computed(() => saveMcp.isPending.value)
const isMcpBusy = computed(() => syncMcp.isPending.value || toggleMcp.isPending.value || removeMcp.isPending.value)
const selectedPresetDescription = computed(() => selectedPreset.value?.description ?? null)

function isToolsExpanded(slug: string) {
  return expandedTools.has(slug)
}
function runTogglePlugin(plugin: PluginListing) {
  togglePlugin.mutate(plugin)
}
function runSyncMcp(slug: string) {
  syncMcp.mutate(slug)
}
function runToggleMcp(server: McpServerView) {
  toggleMcp.mutate(server)
}
function runRemoveMcp(slug: string) {
  removeMcp.mutate(slug)
}

const canSubmitMcp = computed(() => {
  const slugOk = effectiveSlug.value.length >= 2
  const nameOk = form.name.trim().length > 0
  const urlOk = form.url.trim().length > 0
  const headerOk = form.authKind !== 'header' || form.authHeaderName.trim().length > 0
  return slugOk && nameOk && urlOk && headerOk && !saveMcp.isPending.value
})

function formatSyncTime(iso: string | null) {
  if (!iso) return 'Never synced'
  return new Date(iso).toLocaleString()
}

function authSummary(server: McpServerView) {
  if (server.authKind === 'bearer') return 'Bearer auth'
  if (server.authKind === 'header') return `Header (${server.authHeaderName || 'custom'})`
  return 'No auth'
}

function effectLabel(effect: McpToolView['effect']) {
  if (effect === 'Read') return 'Read · auto'
  if (effect === 'Write') return 'Write · asks approval'
  return 'Destructive · asks every time'
}
</script>

<template>
  <AdminPage
    title="Integrations"
    description="Manage built-in plugins and remote Streamable HTTP MCP tool servers across your organization."
  >
    <!-- Built-in plugins -->
    <section aria-labelledby="bundled-plugins-heading" class="flex flex-col gap-3">
      <div>
        <h2 id="bundled-plugins-heading" class="text-base font-semibold">Built-in plugins</h2>
        <p class="text-sm text-muted-foreground">
          Disable a bundled plugin if your org prefers MCP servers or saved secrets instead. Turning a plugin off hides its tools and personal connections cards and blocks tool calls immediately.
        </p>
      </div>

      <p v-if="pluginError" data-plugin-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
        {{ pluginError }}
      </p>
      <p v-else-if="pluginsLoadError" data-plugin-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
        {{ pluginsLoadError }}
      </p>

      <div v-if="pluginsPending" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true">
        <Skeleton v-for="n in 2" :key="n" class="h-12 w-full" />
      </div>

      <div v-else class="grid gap-3 md:grid-cols-2">
        <Card v-for="plugin in plugins" :key="plugin.id" :data-plugin="plugin.id" class="shadow-soft">
          <CardHeader class="flex flex-row items-start justify-between gap-3 space-y-0 pb-3">
            <div class="min-w-0">
              <div class="flex items-center gap-2">
                <CardTitle class="text-base">{{ plugin.name }}</CardTitle>
                <Badge :variant="plugin.enabled ? 'secondary' : 'outline'" :data-plugin-status="plugin.id">
                  {{ plugin.enabled ? 'Enabled' : 'Disabled' }}
                </Badge>
              </div>
              <CardDescription class="mt-1">{{ plugin.description }}</CardDescription>
            </div>
            <Button
              type="button"
              size="sm"
              :variant="plugin.enabled ? 'outline' : 'default'"
              :disabled="isTogglingPlugin"
              :data-plugin-toggle="plugin.id"
              @click="runTogglePlugin(plugin)"
            >
              {{ plugin.enabled ? 'Disable' : 'Enable' }}
            </Button>
          </CardHeader>
          <CardContent class="flex flex-wrap gap-1.5 pt-0 text-xs text-muted-foreground">
            <Badge v-if="plugin.toolNames.length" variant="outline">
              {{ plugin.toolNames.length }} tool{{ plugin.toolNames.length === 1 ? '' : 's' }}
            </Badge>
            <Badge v-if="plugin.connectionKindIds.length" variant="outline">
              {{ plugin.connectionKindIds.join(', ') }} connection
            </Badge>
          </CardContent>
        </Card>
      </div>
    </section>

    <!-- Streamable HTTP MCP servers -->
    <section aria-labelledby="mcp-servers-heading" class="flex flex-col gap-3">
      <div class="flex flex-wrap items-start justify-between gap-3">
        <div class="max-w-2xl">
          <h2 id="mcp-servers-heading" class="text-base font-semibold">MCP servers (Streamable HTTP)</h2>
          <p class="text-sm text-muted-foreground">
            Connect remote HTTPS or local container HTTP MCP endpoints to give agents external tools without bundling plugins.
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
        <Button type="button" data-add-mcp :disabled="formOpen && editingSlug === null" @click="openCreate()">
          <Plus class="size-4" />
          Add MCP server
        </Button>
      </div>

      <!-- Collapsible setup guide -->
      <div v-if="guideOpen" data-mcp-guide class="rounded-2xl border bg-muted/30 px-4 py-3 text-xs leading-relaxed text-muted-foreground">
        <ol class="flex list-decimal flex-col gap-1.5 pl-4">
          <li>
            <span class="font-medium text-foreground">Use a Streamable HTTP URL:</span>
            Paste a hosted HTTPS URL (for example <code class="font-mono text-foreground">https://learn.microsoft.com/api/mcp</code> or <code class="font-mono text-foreground">https://mcp.context7.com/mcp</code>) or an internal container/LAN URL (<code class="font-mono text-foreground">http://host:port/mcp</code> — auto-approved on your org network when saved).
          </li>
          <li>
            <span class="font-medium text-foreground">Bridging local <code class="font-mono">stdio</code> / <code class="font-mono">npx</code> servers:</span>
            Meshstead does not execute local <code class="font-mono">npx</code>/<code class="font-mono">uvx</code> MCP binaries directly inside core. Wrap stdio servers in a sidecar container using <code class="font-mono">mcp-proxy</code> or <code class="font-mono">supergateway</code> and connect its HTTP endpoint here.
          </li>
          <li>
            <span class="font-medium text-foreground">Enable on an agent:</span>
            Once saved, go to <RouterLink to="/admin/agents" class="font-medium text-foreground underline">Admin → Agents</RouterLink> and turn on tools in the <span class="font-medium text-foreground">MCP: &lt;Server&gt;</span> group. <code class="font-mono">Read</code> tools run automatically; <code class="font-mono">Write</code> and <code class="font-mono">Destructive</code> tools prompt for approval.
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

      <p v-if="mcpError" data-mcp-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
        {{ mcpError }}
      </p>
      <p v-else-if="mcpLoadError" data-mcp-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
        {{ mcpLoadError }}
      </p>

      <!-- Add / Edit form card -->
      <Card v-if="formOpen" data-mcp-form class="border-primary/40 shadow-soft">
        <CardHeader>
          <CardTitle class="text-base">{{ editingSlug ? `Edit MCP server "${form.name || editingSlug}"` : 'Connect Streamable HTTP MCP server' }}</CardTitle>
          <CardDescription>
            Meshstead tests the endpoint and discovers its tools before saving.
          </CardDescription>
        </CardHeader>
        <CardContent>
          <form class="flex flex-col gap-4" @submit.prevent="saveMcp.mutate()">
            <!-- Quick-start presets (Add only) -->
            <div v-if="editingSlug === null" class="flex flex-col gap-2">
              <span class="text-xs font-medium text-muted-foreground">Start from a preset or example</span>
              <div class="flex flex-wrap gap-2">
                <Button
                  v-for="preset in mcpPresets"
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

            <FieldGroup class="grid gap-4 md:grid-cols-2">
              <Field>
                <FieldLabel for="mcp-name">Display name</FieldLabel>
                <Input
                  id="mcp-name"
                  v-model="form.name"
                  placeholder="e.g. Microsoft Learn, Linear, Playwright"
                  data-mcp-name
                />
                <FieldDescription>Shown in Agents tool groups (`MCP: &lt;Display name&gt;`).</FieldDescription>
              </Field>

              <Field>
                <FieldLabel for="mcp-url">Endpoint URL</FieldLabel>
                <Input
                  id="mcp-url"
                  v-model="form.url"
                  type="url"
                  placeholder="https://mcp.example.com/mcp"
                  data-mcp-url
                />
                <FieldDescription>Streamable HTTP endpoint (`https://` or local LAN `http://`).</FieldDescription>
              </Field>
            </FieldGroup>

            <FieldGroup class="grid gap-4 md:grid-cols-2">
              <Field>
                <FieldLabel for="mcp-auth-kind">Authentication</FieldLabel>
                <Select v-model="form.authKind">
                  <SelectTrigger id="mcp-auth-kind" data-mcp-auth-kind>
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value="none">None (public or internal trust)</SelectItem>
                    <SelectItem value="bearer">Bearer token (`Authorization: Bearer …`)</SelectItem>
                    <SelectItem value="header">Custom header (e.g. `X-API-Key`)</SelectItem>
                  </SelectContent>
                </Select>
              </Field>

              <Field v-if="form.authKind === 'header'">
                <FieldLabel for="mcp-auth-header">Header name</FieldLabel>
                <Input id="mcp-auth-header" v-model="form.authHeaderName" placeholder="X-API-Key" data-mcp-header />
              </Field>
            </FieldGroup>

            <Field v-if="form.authKind !== 'none'">
              <FieldLabel for="mcp-secret">Token / secret</FieldLabel>
              <Input
                id="mcp-secret"
                v-model="form.secret"
                type="password"
                autocomplete="new-password"
                :placeholder="editingSlug ? 'Leave blank to keep existing secret' : 'Paste API token or header secret'"
                data-mcp-secret
              />
              <FieldDescription>Sealed at rest and automatically scrubbed from tool output and logs.</FieldDescription>
            </Field>

            <!-- Auto-derived tool prefix (secondary / optional override) -->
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
            Connect any Streamable HTTP endpoint (hosted HTTPS or a local container/LAN URL). Meshstead discovers its tools automatically, then you enable them per agent in <span class="font-medium text-foreground">Admin → Agents</span>.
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
        </div>
      </Empty>

      <div v-else class="flex flex-col gap-3">
        <Card v-for="server in mcpServers" :key="server.slug" :data-mcp-server="server.slug" class="shadow-soft">
          <CardHeader class="flex flex-col gap-3 pb-3 sm:flex-row sm:items-start sm:justify-between">
            <div class="min-w-0">
              <div class="flex flex-wrap items-center gap-2">
                <CardTitle class="text-base">{{ server.name }}</CardTitle>
                <Badge variant="outline" class="font-mono text-xs">{{ server.slug }}</Badge>
                <Badge :variant="server.enabled ? 'secondary' : 'outline'" :data-mcp-status="server.slug">
                  {{ server.enabled ? 'Active' : 'Paused' }}
                </Badge>
                <Badge variant="outline">{{ authSummary(server) }}</Badge>
              </div>
              <p class="mt-1 truncate font-mono text-xs text-muted-foreground">{{ server.url }}</p>
              <p class="mt-1 text-xs text-muted-foreground">
                Last synced: {{ formatSyncTime(server.lastSyncedAt) }} · {{ server.tools.length }} tool{{ server.tools.length === 1 ? '' : 's' }}
              </p>
              <p v-if="server.lastSyncError" role="alert" class="mt-2 rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-1.5 text-xs font-medium text-destructive">
                Sync error: {{ server.lastSyncError }}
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
              <RouterLink
                to="/admin/agents"
                class="inline-flex items-center gap-1 text-xs font-medium text-muted-foreground underline-offset-4 hover:text-foreground hover:underline"
              >
                Assign in Agents
                <ArrowRight class="size-3" />
              </RouterLink>
            </div>

            <div v-if="isToolsExpanded(server.slug)" class="mt-3 flex flex-col divide-y rounded-xl border bg-muted/20">
              <div v-for="tool in server.tools" :key="tool.toolName" class="flex flex-col gap-1 px-3 py-2 text-xs">
                <div class="flex flex-wrap items-center gap-2">
                  <span class="font-mono font-semibold text-foreground">{{ tool.toolName }}</span>
                  <Badge variant="outline" class="text-[11px]">{{ effectLabel(tool.effect) }}</Badge>
                  <span v-if="tool.remoteName !== tool.toolName" class="text-muted-foreground">({{ tool.remoteName }})</span>
                </div>
                <p v-if="tool.description" class="text-muted-foreground">{{ tool.description }}</p>
              </div>
            </div>
          </CardContent>
        </Card>
      </div>
    </section>

    <Dialog :open="confirmDelete !== null" @update:open="(open) => { if (!open) confirmDelete = null }">
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Remove MCP server</DialogTitle>
          <DialogDescription>
            Remove <span class="font-semibold">{{ confirmDelete?.name }}</span> ({{ confirmDelete?.slug }}) and its stored credentials? Agents configured with its tools will no longer be offered them.
          </DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" @click="confirmDelete = null">Cancel</Button>
          <Button
            type="button"
            variant="destructive"
            :disabled="isMcpBusy"
            data-mcp-confirm-delete
            @click="confirmDelete && runRemoveMcp(confirmDelete.slug)"
          >
            Remove
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
