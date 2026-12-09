<script setup lang="ts">
import { ArrowRight, ChevronDown, ChevronRight, Code2, ExternalLink, HelpCircle, Info, Lock, LockOpen, Pause, Play, Plug, Plus, RefreshCw, Search, Sparkles, Terminal, Trash2, X } from '@lucide/vue'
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
import { Textarea } from '@/shared/ui/textarea'
import {
  deleteMcpServer,
  listMcpServers,
  listPlugins,
  saveMcpServer,
  searchMcpRegistry,
  setMcpServerEnabled,
  setPluginEnabled,
  syncMcpServer,
  type McpRegistryEntry,
  type McpServerInput,
  type McpServerView,
  type McpToolView,
  type PluginListing,
} from '../integrationsApi'
import { formatMcpArgs, looksLikeSecretEnvKey, mcpPresets, parseMcpArgs, parseMcpJsonSnippet, slugifyMcpName, type McpPreset } from '../mcpPresets'
import AdminPage from '../components/AdminPage.vue'

let nextEnvRowId = 0
type EnvRow = {
  id: string
  key: string
  value: string
  isSecret: boolean
  secretManual?: boolean
  saved?: boolean
  description?: string
  required?: boolean
}
const makeEnvRow = (row: Omit<EnvRow, 'id'>): EnvRow => ({ id: `env-${++nextEnvRowId}`, ...row })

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
const catalogOpen = ref(false)
const catalogSearchInput = ref('')
const catalogSubmittedQuery = ref('')
const catalogSelectedSlug = ref<{ name: string; slug: string } | null>(null)
const selectedCatalogEntry = ref<McpRegistryEntry | null>(null)
const editingSlug = ref<string | null>(null)
const selectedPresetId = ref<string | null>(null)
const customSlugOpen = ref(false)
const jsonImporterOpen = ref(false)
const jsonSnippet = ref('')
const jsonError = ref<string | null>(null)

const catalogQuery = useQuery({
  queryKey: computed(() => keys.mcp.registry(catalogSubmittedQuery.value)),
  queryFn: () => searchMcpRegistry(catalogSubmittedQuery.value),
  enabled: catalogOpen,
})

const catalogItems = computed(() => catalogQuery.data.value?.items ?? [])
const catalogWarning = computed(() => catalogQuery.data.value?.warning ?? null)
const catalogPending = computed(() => catalogQuery.isPending.value)
const catalogError = computed(() => (catalogQuery.error.value ? messageOf(catalogQuery.error.value, 'Could not search MCP catalog.') : null))

const form = reactive({
  transport: 'http' as 'http' | 'stdio',
  slug: '',
  name: '',
  url: '',
  authKind: 'none' as 'none' | 'bearer' | 'header',
  authHeaderName: 'X-API-Key',
  secret: '',
  command: 'npx',
  argsText: '',
  envRows: [] as EnvRow[],
  enabled: true,
})

const expandedTools = reactive(new Set<string>())
const confirmDelete = ref<McpServerView | null>(null)

function messageOf(err: unknown, fallback: string) {
  return err instanceof ApiError ? err.message : fallback
}

const existingSlugs = computed(() => mcpServers.value.map((s) => s.slug))
const selectedPreset = computed(() => mcpPresets.find((p) => p.id === selectedPresetId.value) ?? null)
const visiblePresets = computed(() => mcpPresets.filter((p) => p.transport === form.transport))

const effectiveSlug = computed(() => {
  if (editingSlug.value !== null) return editingSlug.value
  if (customSlugOpen.value && form.slug.trim() !== '') return slugifyMcpName(form.slug)
  if (catalogSelectedSlug.value && form.name.trim() === catalogSelectedSlug.value.name) {
    return existingSlugs.value.includes(catalogSelectedSlug.value.slug)
      ? slugifyMcpName(catalogSelectedSlug.value.slug, existingSlugs.value)
      : catalogSelectedSlug.value.slug
  }
  if (selectedPreset.value?.slug && form.name.trim() === selectedPreset.value.name) return selectedPreset.value.slug
  return slugifyMcpName(form.name, existingSlugs.value)
})

function resetForm(transport: 'http' | 'stdio' = 'http') {
  editingSlug.value = null
  selectedPresetId.value = null
  catalogSelectedSlug.value = null
  selectedCatalogEntry.value = null
  customSlugOpen.value = false
  jsonImporterOpen.value = false
  jsonSnippet.value = ''
  jsonError.value = null
  form.transport = transport
  form.slug = ''
  form.name = ''
  form.url = ''
  form.authKind = 'none'
  form.authHeaderName = 'X-API-Key'
  form.secret = ''
  form.command = 'npx'
  form.argsText = ''
  form.envRows = []
  form.enabled = true
  mcpError.value = null
}

function setTransport(next: 'http' | 'stdio') {
  if (editingSlug.value !== null || form.transport === next) return
  selectedPresetId.value = null
  catalogSelectedSlug.value = null
  selectedCatalogEntry.value = null
  form.transport = next
  mcpError.value = null
}

function applyPreset(preset: McpPreset) {
  selectedPresetId.value = preset.id
  catalogSelectedSlug.value = null
  selectedCatalogEntry.value = null
  customSlugOpen.value = false
  form.transport = preset.transport
  form.name = preset.name
  form.slug = preset.slug
  form.url = preset.url
  form.authKind = preset.authKind
  form.authHeaderName = preset.authHeaderName ?? 'X-API-Key'
  form.secret = ''
  form.command = preset.command ?? 'npx'
  form.argsText = formatMcpArgs(preset.args)
  form.envRows = (preset.envKeys ?? []).map((key) => makeEnvRow({ key, value: '', isSecret: looksLikeSecretEnvKey(key), secretManual: true }))
  mcpError.value = null
}

function toggleCatalog() {
  catalogOpen.value = !catalogOpen.value
}

function submitCatalogSearch() {
  catalogSubmittedQuery.value = catalogSearchInput.value.trim()
}

function openFromCatalog(entry: McpRegistryEntry) {
  resetForm(entry.transport)
  catalogSelectedSlug.value = { name: entry.name, slug: entry.slug }
  selectedCatalogEntry.value = entry
  form.transport = entry.transport
  form.name = entry.name
  form.slug = entry.slug
  form.url = entry.url ?? ''
  form.authKind = entry.authKind
  form.authHeaderName = entry.authHeaderName ?? 'X-API-Key'
  form.secret = ''
  form.command = entry.command ?? 'npx'
  form.argsText = formatMcpArgs(entry.args)
  form.envRows = entry.envVars?.length
    ? entry.envVars.map((v) =>
        makeEnvRow({
          key: v.key,
          value: !v.isSecret ? (v.defaultValue ?? '') : '',
          isSecret: v.isSecret,
          secretManual: true,
          description: v.description ?? undefined,
          required: v.isRequired ?? false,
        }),
      )
    : (entry.envKeys ?? []).map((key) => makeEnvRow({ key, value: '', isSecret: looksLikeSecretEnvKey(key), secretManual: true }))
  catalogOpen.value = false
  formOpen.value = true
}

function openCreate(preset?: McpPreset, withJsonImporter = false) {
  resetForm(preset?.transport ?? 'http')
  if (preset) applyPreset(preset)
  jsonImporterOpen.value = withJsonImporter
  formOpen.value = true
}

function openWithMsLearn() {
  openCreate(mcpPresets.find((p) => p.id === 'mslearn'))
}

function openWithPlaywright() {
  openCreate(mcpPresets.find((p) => p.id === 'playwright'))
}

function openEdit(server: McpServerView) {
  editingSlug.value = server.slug
  selectedPresetId.value = null
  catalogSelectedSlug.value = null
  selectedCatalogEntry.value = null
  customSlugOpen.value = false
  jsonImporterOpen.value = false
  form.transport = server.transport
  form.slug = server.slug
  form.name = server.name
  form.url = server.url
  form.authKind = server.authKind
  form.authHeaderName = server.authHeaderName ?? 'X-API-Key'
  form.secret = ''
  form.command = server.command ?? 'npx'
  form.argsText = formatMcpArgs(server.args)
  form.envRows = server.envEntries?.length
    ? server.envEntries.map((e) =>
        makeEnvRow({
          key: e.key,
          value: e.value ?? '',
          isSecret: e.isSecret,
          secretManual: true,
          saved: e.isSecret,
        }),
      )
    : (server.envKeys ?? []).map((key) => makeEnvRow({ key, value: '', isSecret: true, secretManual: true, saved: true }))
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

function addEnvRow() {
  form.envRows.push(makeEnvRow({ key: '', value: '', isSecret: false }))
}

function removeEnvRow(idx: number) {
  form.envRows.splice(idx, 1)
}

function onEnvKeyInput(row: EnvRow) {
  if (!row.secretManual && !row.saved) {
    row.isSecret = looksLikeSecretEnvKey(row.key)
  }
}

function toggleEnvSecret(row: EnvRow) {
  row.secretManual = true
  row.isSecret = !row.isSecret
  if (!row.isSecret) row.saved = false
}

function applyJsonSnippet() {
  const parsed = parseMcpJsonSnippet(jsonSnippet.value)
  if (!parsed.ok) {
    jsonError.value = parsed.error
    return
  }
  jsonError.value = null
  selectedPresetId.value = null
  selectedCatalogEntry.value = null
  form.transport = parsed.transport
  if (parsed.name && editingSlug.value === null) form.name = parsed.name
  if (parsed.transport === 'stdio') {
    form.command = parsed.command
    form.argsText = formatMcpArgs(parsed.args)
    form.envRows = parsed.env.map((e) =>
      makeEnvRow({
        key: e.key,
        value: e.value,
        isSecret: looksLikeSecretEnvKey(e.key),
        secretManual: true,
      }),
    )
  } else {
    form.url = parsed.url
    form.authKind = parsed.authKind
    form.authHeaderName = parsed.authHeaderName ?? 'X-API-Key'
    form.secret = parsed.secret ?? ''
  }
  jsonImporterOpen.value = false
  mcpError.value = null
}

function cancelForm() {
  formOpen.value = false
  resetForm()
}

function toggleToolsExpanded(slug: string) {
  if (expandedTools.has(slug)) expandedTools.delete(slug)
  else expandedTools.add(slug)
}

function safeDocsUrl(entry: McpRegistryEntry | null): string | null {
  if (!entry) return null
  const candidate = entry.websiteUrl || entry.repositoryUrl
  if (!candidate) return null
  return /^https?:\/\//i.test(candidate.trim()) ? candidate.trim() : null
}

function catalogReadiness(entry: McpRegistryEntry): { label: string; variant: 'secondary' | 'outline' } {
  const hasSecretEnv = entry.envVars?.some((v) => v.isSecret) || (!entry.envVars?.length && entry.envKeys.some(looksLikeSecretEnvKey))
  if (entry.authKind !== 'none' || hasSecretEnv) return { label: 'API key', variant: 'outline' }
  if ((entry.envVars?.length ?? entry.envKeys.length) > 0) return { label: 'Needs config', variant: 'outline' }
  return { label: 'No setup', variant: 'secondary' }
}

function isLocalOrRawTcpStdio(entry: McpRegistryEntry): boolean {
  if (entry.transport !== 'stdio') return false
  const haystack = [entry.id, entry.name, entry.description, ...entry.args].join(' ').toLowerCase()
  return /\b(postgres|postgresql|mysql|mariadb|mssql|redis|mongodb|sqlite|filesystem|obsidian|apple[- ]notes|imessage)\b/.test(haystack)
}

const parsedArgsPreview = computed(() => parseMcpArgs(form.argsText))

const mcpErrorHint = computed(() => {
  const msg = mcpError.value
  if (!msg) return null
  if (/unable to open database|enoent|no such file|failed to read|package\.json/i.test(msg)) {
    return 'Sandboxed MCP servers run inside an isolated microVM where persistent files live under /workspace/... Make sure each argument is separated cleanly (space or new line), or for read-only DB servers like @database-mcp/sqlite, add --allow-write to Arguments or use :memory:.'
  }
  if (/\b401\b|\b403\b|unauthorized|forbidden/i.test(msg)) {
    return 'Verify your API key or custom header, or if installing a sandboxed package, check workspace network access in Workspace & Network → Sandbox.'
  }
  return null
})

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
    const nonEmptyRows = form.envRows.filter((r) => r.key.trim().length > 0)
    const secretEnv = Object.fromEntries(
      nonEmptyRows.filter((r) => r.isSecret).map((r) => [r.key.trim(), r.value !== '' ? r.value : null]),
    )
    const plainEnv = Object.fromEntries(
      nonEmptyRows.filter((r) => !r.isSecret).map((r) => [r.key.trim(), r.value]),
    )
    const payload: McpServerInput =
      form.transport === 'stdio'
        ? {
            name: form.name.trim(),
            transport: 'stdio',
            command: form.command.trim(),
            args: parseMcpArgs(form.argsText),
            env: secretEnv,
            plainEnv,
            enabled: form.enabled,
          }
        : {
            name: form.name.trim(),
            transport: 'http',
            url: form.url.trim(),
            authKind: form.authKind,
            authHeaderName: form.authKind === 'header' ? form.authHeaderName.trim() : null,
            secret: form.authKind !== 'none' && form.secret !== '' ? form.secret : null,
            enabled: form.enabled,
          }
    return saveMcpServer(slug, payload)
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
  if (saveMcp.isPending.value) return false
  if (effectiveSlug.value.length < 2) return false
  if (form.name.trim().length === 0) return false
  if (form.transport === 'stdio') return form.command.trim().length > 0
  if (form.url.trim().length === 0) return false
  if (form.authKind === 'header' && form.authHeaderName.trim().length === 0) return false
  return true
})

function formatSyncTime(iso: string | null) {
  if (!iso) return 'Never synced'
  return new Date(iso).toLocaleString()
}

function serverSubtitle(server: McpServerView) {
  if (server.transport === 'stdio') {
    const cmd = [server.command, ...(server.args ?? [])].filter(Boolean).join(' ')
    return cmd || '(sandboxed command)'
  }
  return server.url
}

function authSummary(server: McpServerView) {
  if (server.transport === 'stdio') {
    const entries = server.envEntries ?? (server.envKeys ?? []).map((key) => ({ key, value: null, isSecret: true }))
    const secrets = entries.filter((e) => e.isSecret).length
    const plain = entries.filter((e) => !e.isSecret).length
    if (secrets > 0 && plain > 0) return `${plain} env + ${secrets} secret${secrets === 1 ? '' : 's'}`
    if (secrets > 0) return `${secrets} sealed secret${secrets === 1 ? '' : 's'}`
    if (plain > 0) return `${plain} env var${plain === 1 ? '' : 's'}`
    return 'Sandboxed microVM'
  }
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
    description="Manage built-in plugins and MCP tool servers (remote HTTP or sandboxed commands) across your organization."
  >
    <!-- Built-in plugins -->
    <section aria-labelledby="bundled-plugins-heading" class="flex flex-col gap-3">
      <div>
        <h2 id="bundled-plugins-heading" class="text-base font-semibold">Built-in plugins</h2>
        <p class="text-sm text-muted-foreground">
          Disable a bundled plugin if your organization prefers MCP servers or saved secrets instead. Turning a plugin off hides its tools and personal connections and blocks tool calls immediately.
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

    <!-- MCP servers -->
    <section aria-labelledby="mcp-servers-heading" class="flex flex-col gap-3">
      <div class="flex flex-wrap items-start justify-between gap-3">
        <div class="max-w-2xl">
          <h2 id="mcp-servers-heading" class="text-base font-semibold">MCP servers</h2>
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

      <!-- Browse MCP catalog drawer -->
      <Card v-if="catalogOpen" data-mcp-catalog class="border-primary/30 shadow-soft">
        <CardHeader class="pb-3">
          <div class="flex flex-wrap items-start justify-between gap-2">
            <div>
              <CardTitle class="text-base">Browse MCP catalog</CardTitle>
              <CardDescription>
                Search curated servers and the official MCP Registry, then click Install to prefill setup.
              </CardDescription>
            </div>
            <Button type="button" size="sm" variant="ghost" aria-label="Close catalog" @click="catalogOpen = false">
              <X class="size-4" />
            </Button>
          </div>
          <form class="mt-2 flex flex-wrap gap-2" @submit.prevent="submitCatalogSearch">
            <Input
              v-model="catalogSearchInput"
              type="search"
              placeholder="Search registry (e.g. context7, playwright, github, sqlite)…"
              class="min-w-56 flex-1"
              data-mcp-catalog-search
            />
            <Button type="submit" size="sm" variant="secondary" data-mcp-catalog-submit>
              <Search class="size-3.5" />
              Search
            </Button>
          </form>
        </CardHeader>
        <CardContent class="flex flex-col gap-3">
          <p data-mcp-catalog-scope-note class="rounded-xl border bg-muted/30 px-3 py-2 text-xs text-muted-foreground">
            Sandboxed <code class="font-mono text-foreground">stdio</code> servers run inside isolated microVMs with HTTPS-only egress. Servers needing local files or raw-TCP databases (Postgres, MySQL, Redis, existing SQLite files) need a <span class="font-medium text-foreground">Remote HTTP</span> MCP container instead.
          </p>
          <p v-if="catalogError" role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-medium text-destructive" data-mcp-catalog-error>
            {{ catalogError }}
          </p>
          <p v-else-if="catalogWarning" class="rounded-xl border bg-muted/50 px-3 py-2 text-xs text-muted-foreground" data-mcp-catalog-warning>
            {{ catalogWarning }}
          </p>

          <div v-if="catalogPending" class="flex flex-col gap-2" aria-busy="true">
            <Skeleton v-for="n in 3" :key="n" class="h-14 w-full" />
          </div>

          <p v-else-if="!catalogItems.length" class="py-4 text-center text-sm text-muted-foreground" data-mcp-catalog-empty>
            No matching MCP servers found. Try a broader query or paste a custom URL / command with Add MCP server.
          </p>

          <div v-else class="grid gap-2.5 sm:grid-cols-2">
            <div
              v-for="entry in catalogItems"
              :key="entry.id"
              :data-mcp-catalog-item="entry.slug"
              class="flex flex-col justify-between gap-2.5 rounded-xl border bg-card p-3"
            >
              <div class="flex flex-col gap-1">
                <div class="flex flex-wrap items-center gap-1.5">
                  <span class="font-semibold">{{ entry.name }}</span>
                  <Badge variant="outline" class="text-[11px]">
                    {{ entry.transport === 'stdio' ? 'Sandboxed stdio' : 'HTTP' }}
                  </Badge>
                  <Badge :variant="catalogReadiness(entry).variant" class="text-[11px]" data-mcp-catalog-readiness>
                    {{ catalogReadiness(entry).label }}
                  </Badge>
                  <Badge variant="secondary" class="text-[11px]">
                    {{ entry.source === 'curated' ? 'Featured' : 'Registry' }}
                  </Badge>
                </div>
                <p v-if="entry.description" class="line-clamp-2 text-xs text-muted-foreground">{{ entry.description }}</p>
                <p class="truncate font-mono text-[11px] text-muted-foreground">
                  {{ entry.transport === 'stdio' ? [entry.command, ...entry.args].filter(Boolean).join(' ') : entry.url }}
                </p>
                <p v-if="entry.envKeys.length" class="text-[11px] text-muted-foreground">
                  Config / env: <span class="font-mono">{{ entry.envKeys.join(', ') }}</span>
                </p>
                <p v-if="isLocalOrRawTcpStdio(entry)" data-mcp-catalog-compat-note class="text-[11px] font-medium text-notice-foreground">
                  Local files or raw-TCP DBs need a Remote HTTP server (sandbox has HTTPS-only egress and no host disk).
                </p>
              </div>
              <div class="flex items-center justify-between gap-2">
                <span class="flex items-center gap-2 font-mono text-[11px] text-muted-foreground">
                  <span>mcp_{{ entry.slug }}_*</span>
                  <a
                    v-if="safeDocsUrl(entry)"
                    :href="safeDocsUrl(entry)!"
                    target="_blank"
                    rel="noopener noreferrer"
                    class="inline-flex items-center gap-0.5 font-sans font-medium text-foreground underline-offset-4 hover:underline"
                    data-mcp-catalog-docs
                  >
                    Docs
                    <ExternalLink class="size-3" />
                  </a>
                </span>
                <Button type="button" size="sm" data-mcp-catalog-install @click="openFromCatalog(entry)">
                  Install
                </Button>
              </div>
            </div>
          </div>
        </CardContent>
      </Card>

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
          <form class="flex flex-col gap-4" @submit.prevent="saveMcp.mutate()">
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

            <!-- Collapsible JSON snippet importer -->
            <div v-if="jsonImporterOpen" class="flex flex-col gap-2 rounded-xl border bg-muted/30 p-3.5">
              <FieldLabel for="mcp-json-input">Paste <code class="font-mono">mcpServers</code> JSON (from Claude Desktop or README)</FieldLabel>
              <Textarea
                id="mcp-json-input"
                v-model="jsonSnippet"
                rows="4"
                class="font-mono text-xs"
                placeholder='{"mcpServers":{"playwright":{"command":"npx","args":["-y","@playwright/mcp@latest"]}}}'
                data-mcp-json-input
              />
              <p v-if="jsonError" role="alert" class="text-xs font-medium text-destructive" data-mcp-json-error>
                {{ jsonError }}
              </p>
              <div class="flex justify-end gap-2">
                <Button type="button" size="sm" variant="outline" @click="jsonImporterOpen = false">Cancel</Button>
                <Button type="button" size="sm" data-mcp-json-apply @click="applyJsonSnippet">Import fields</Button>
              </div>
            </div>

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

            <template v-if="form.transport === 'http'">
              <Field>
                <FieldLabel for="mcp-url">Endpoint URL</FieldLabel>
                <Input
                  id="mcp-url"
                  v-model="form.url"
                  type="url"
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

              <!-- Environment variables (plain config or sealed secrets) -->
              <div class="flex flex-col gap-2">
                <div class="flex items-center justify-between gap-2">
                  <div>
                    <span class="text-sm font-medium">Environment variables</span>
                    <p class="text-xs text-muted-foreground">Plain values are visible and saved as config; mark tokens or passwords as Secret to seal at rest and scrub from outputs.</p>
                  </div>
                  <Button type="button" size="sm" variant="outline" data-mcp-env-add @click="addEnvRow">
                    <Plus class="size-3.5" />
                    Add variable
                  </Button>
                </div>

                <div v-for="(row, idx) in form.envRows" :key="row.id" data-mcp-env-row class="flex flex-col gap-1">
                  <div class="grid grid-cols-[1fr_1fr_auto_auto] items-center gap-2">
                    <Input
                      v-model="row.key"
                      placeholder="ENV_VAR_NAME"
                      class="font-mono text-xs"
                      data-mcp-env-key
                      @update:model-value="onEnvKeyInput(row)"
                    />
                    <Input
                      v-model="row.value"
                      :type="row.isSecret ? 'password' : 'text'"
                      :autocomplete="row.isSecret ? 'new-password' : 'off'"
                      :placeholder="row.isSecret ? (row.saved ? 'Saved — leave blank to keep' : 'Secret value') : 'Plain value (e.g. /workspace/app.db)'"
                      class="font-mono text-xs"
                      data-mcp-env-val
                    />
                    <Button
                      type="button"
                      size="sm"
                      :variant="row.isSecret ? 'secondary' : 'outline'"
                      :aria-pressed="row.isSecret"
                      :title="row.isSecret ? 'Sealed secret (click to make plain config)' : 'Plain config value (click to mark as secret)'"
                      data-mcp-env-secret
                      @click="toggleEnvSecret(row)"
                    >
                      <Lock v-if="row.isSecret" class="size-3.5" />
                      <LockOpen v-else class="size-3.5" />
                      {{ row.isSecret ? 'Secret' : 'Plain' }}
                    </Button>
                    <Button type="button" size="icon-sm" variant="ghost" aria-label="Remove variable" data-mcp-env-remove @click="removeEnvRow(idx)">
                      <X class="size-4" />
                    </Button>
                  </div>
                  <p v-if="row.description || row.required !== undefined" data-mcp-env-meta class="flex flex-wrap items-center gap-1.5 pl-1 text-[11px] text-muted-foreground">
                    <Badge v-if="row.required !== undefined" :variant="row.required ? 'secondary' : 'outline'" class="text-[10px]">
                      {{ row.required ? 'Required' : 'Optional' }}
                    </Badge>
                    <span v-if="row.description">{{ row.description }}</span>
                  </p>
                </div>
              </div>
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
                <Badge variant="outline">{{ authSummary(server) }}</Badge>
              </div>
              <p class="mt-1 truncate font-mono text-xs text-muted-foreground">{{ serverSubtitle(server) }}</p>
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
