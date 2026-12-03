<script setup lang="ts">
import { ChevronDown, ChevronRight, Pause, Play, Plug, Plus, RefreshCw, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, ref } from 'vue'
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
  type PluginListing,
} from '../integrationsApi'
import AdminPage from '../components/AdminPage.vue'

const queryClient = useQueryClient()

const pluginsQuery = useQuery({ queryKey: keys.plugins.all(), queryFn: listPlugins })
const mcpQuery = useQuery({ queryKey: keys.mcp.all(), queryFn: listMcpServers })

const plugins = computed(() => pluginsQuery.data.value ?? [])
const mcpServers = computed(() => mcpQuery.data.value ?? [])

const pluginError = ref<string | null>(null)
const mcpError = ref<string | null>(null)

const formOpen = ref(false)
const editingSlug = ref<string | null>(null)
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

function resetForm() {
  editingSlug.value = null
  form.slug = ''
  form.name = ''
  form.url = ''
  form.authKind = 'none'
  form.authHeaderName = 'X-API-Key'
  form.secret = ''
  form.enabled = true
  mcpError.value = null
}

function openCreate() {
  resetForm()
  formOpen.value = true
}

function openEdit(server: McpServerView) {
  editingSlug.value = server.slug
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
    const slug = (editingSlug.value ?? form.slug).trim().toLowerCase()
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
  const slugOk = editingSlug.value !== null || form.slug.trim().length >= 2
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
</script>

<template>
  <AdminPage
    title="Integrations"
    description="Manage built-in plugins and Streamable HTTP MCP tool servers across your organization."
  >
    <!-- Built-in plugins -->
    <section aria-labelledby="bundled-plugins-heading" class="flex flex-col gap-3">
      <div>
        <h2 id="bundled-plugins-heading" class="text-base font-semibold">Built-in plugins</h2>
        <p class="text-sm text-muted-foreground">
          Disable a bundled plugin if your org prefers MCP servers or saved secrets instead. Turning a plugin off hides its tools and personal connections page cards and blocks tool calls immediately.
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
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 id="mcp-servers-heading" class="text-base font-semibold">MCP servers (Streamable HTTP)</h2>
          <p class="text-sm text-muted-foreground">
            Connect remote or sidecar HTTP MCP endpoints (HTTPS or admin-approved LAN hosts). Discovered tools become selectable per agent under <span class="font-medium text-foreground">MCP: &lt;Server&gt;</span>.
          </p>
        </div>
        <Button type="button" data-add-mcp :disabled="formOpen && editingSlug === null" @click="openCreate">
          <Plus class="size-4" />
          Add MCP server
        </Button>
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
            Meshstead tests the connection and discovers tools immediately before saving.
          </CardDescription>
        </CardHeader>
        <CardContent>
          <form class="flex flex-col gap-4" @submit.prevent="saveMcp.mutate()">
            <FieldGroup class="grid gap-4 md:grid-cols-2">
              <Field>
                <FieldLabel for="mcp-slug">Slug</FieldLabel>
                <Input
                  id="mcp-slug"
                  v-model="form.slug"
                  :disabled="editingSlug !== null"
                  placeholder="playwright"
                  data-mcp-slug
                />
                <FieldDescription>Short lowercase identifier used in tool names (`mcp_&lt;slug&gt;_...`).</FieldDescription>
              </Field>
              <Field>
                <FieldLabel for="mcp-name">Display name</FieldLabel>
                <Input id="mcp-name" v-model="form.name" placeholder="Playwright Browser" data-mcp-name />
              </Field>
            </FieldGroup>

            <Field>
              <FieldLabel for="mcp-url">Endpoint URL</FieldLabel>
              <Input
                id="mcp-url"
                v-model="form.url"
                type="url"
                placeholder="https://mcp.example.com/mcp"
                data-mcp-url
              />
              <FieldDescription>Public HTTPS URL, or a local container/LAN HTTP endpoint (automatically added to approved destinations on save).</FieldDescription>
            </Field>

            <FieldGroup class="grid gap-4 md:grid-cols-2">
              <Field>
                <FieldLabel for="mcp-auth-kind">Authentication</FieldLabel>
                <Select v-model="form.authKind">
                  <SelectTrigger id="mcp-auth-kind" data-mcp-auth-kind>
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value="none">None</SelectItem>
                    <SelectItem value="bearer">Bearer token (Authorization header)</SelectItem>
                    <SelectItem value="header">Custom header</SelectItem>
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
                :placeholder="editingSlug ? 'Leave blank to keep existing secret' : 'Enter token or secret'"
                data-mcp-secret
              />
              <FieldDescription>Stored sealed inside Meshstead’s secret store and never returned in API responses or logs.</FieldDescription>
            </Field>

            <div class="flex flex-wrap items-center justify-end gap-2">
              <Button type="button" variant="outline" :disabled="isSavingMcp" data-mcp-cancel @click="cancelForm">
                Cancel
              </Button>
              <Button type="submit" :disabled="!canSubmitMcp" data-mcp-save>
                {{ isSavingMcp ? 'Connecting & syncing…' : 'Save & sync tools' }}
              </Button>
            </div>
          </form>
        </CardContent>
      </Card>

      <div v-if="mcpPending" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true">
        <Skeleton v-for="n in 2" :key="n" class="h-16 w-full" />
      </div>

      <Empty v-else-if="!mcpServers.length && !formOpen" class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
        <EmptyHeader>
          <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Plug class="size-5" /></EmptyMedia>
          <EmptyTitle data-mcp-empty class="font-serif text-lg font-semibold text-foreground">No MCP servers yet.</EmptyTitle>
          <EmptyDescription class="text-muted-foreground">
            Add a Streamable HTTP MCP endpoint to discover remote tools for your agents.
          </EmptyDescription>
        </EmptyHeader>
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
            <button
              type="button"
              class="flex w-full items-center gap-1.5 text-left text-xs font-medium text-muted-foreground hover:text-foreground"
              :data-mcp-tools-toggle="server.slug"
              @click="toggleToolsExpanded(server.slug)"
            >
              <ChevronDown v-if="isToolsExpanded(server.slug)" class="size-3.5" />
              <ChevronRight v-else class="size-3.5" />
              {{ isToolsExpanded(server.slug) ? 'Hide discovered tools' : `Show ${server.tools.length} discovered tool${server.tools.length === 1 ? '' : 's'}` }}
            </button>

            <div v-if="isToolsExpanded(server.slug)" class="mt-3 flex flex-col divide-y rounded-xl border bg-muted/20">
              <div v-for="tool in server.tools" :key="tool.toolName" class="flex flex-col gap-1 px-3 py-2 text-xs">
                <div class="flex flex-wrap items-center gap-2">
                  <span class="font-mono font-semibold text-foreground">{{ tool.toolName }}</span>
                  <Badge variant="outline" class="text-[11px]">{{ tool.effect }}</Badge>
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
