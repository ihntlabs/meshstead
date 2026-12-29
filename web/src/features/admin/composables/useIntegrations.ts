import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, ref, shallowRef, watch, type InjectionKey } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { hasCriticalVettingSignal, isCloudMetadataUrl, type DryRunState, type VettingReportView } from '@/shared/types/vetting'
import {
  deleteMcpServer,
  listMcpServers,
  listPlugins,
  reconnectMcpServer,
  saveMcpServer,
  searchMcpRegistry,
  setMcpServerEnabled,
  setMcpToolEnabled,
  setPluginEnabled,
  syncMcpServer,
  vetMcpServer,
  type McpRegistryEntry,
  type McpServerHealthView,
  type McpServerInput,
  type McpServerView,
  type McpToolView,
  type PluginListing,
} from '../integrationsApi'
import { formatMcpArgs, looksLikeSecretEnvKey, mcpPresets, parseMcpArgs, parseMcpJsonSnippet, slugifyMcpName, type McpPreset } from '../mcpPresets'

let nextEnvRowId = 0

export interface EnvRow {
  id: string
  key: string
  value: string
  isSecret: boolean
  secretManual?: boolean
  saved?: boolean
  description?: string
  required?: boolean
}

export function makeEnvRow(row: Omit<EnvRow, 'id'>): EnvRow {
  return { id: `env-${++nextEnvRowId}`, ...row }
}

function messageOf(err: unknown, fallback: string) {
  return err instanceof ApiError ? err.message : fallback
}

export function safeDocsUrl(entry: McpRegistryEntry | null): string | null {
  if (!entry) return null
  const candidate = entry.websiteUrl || entry.repositoryUrl
  if (!candidate) return null
  return /^https?:\/\//i.test(candidate.trim()) ? candidate.trim() : null
}

export function catalogReadiness(entry: McpRegistryEntry): { label: string; variant: 'secondary' | 'outline' } {
  const hasSecretEnv = entry.envVars?.some((v) => v.isSecret) || (!entry.envVars?.length && entry.envKeys.some(looksLikeSecretEnvKey))
  if (entry.authKind !== 'none' || hasSecretEnv) return { label: 'API key', variant: 'outline' }
  if ((entry.envVars?.length ?? entry.envKeys.length) > 0) return { label: 'Needs config', variant: 'outline' }
  return { label: 'No setup', variant: 'secondary' }
}

export function isLocalOrRawTcpStdio(entry: McpRegistryEntry): boolean {
  if (entry.transport !== 'stdio') return false
  const haystack = [entry.id, entry.name, entry.description, ...entry.args].join(' ').toLowerCase()
  return /\b(postgres|postgresql|mysql|mariadb|mssql|redis|mongodb|sqlite|filesystem|obsidian|apple[- ]notes|imessage)\b/.test(haystack)
}

export function formatSyncTime(iso: string | null) {
  if (!iso) return 'Never synced'
  return new Date(iso).toLocaleString()
}

export function serverSubtitle(server: McpServerView) {
  if (server.transport === 'stdio') {
    const cmd = [server.command, ...(server.args ?? [])].filter(Boolean).join(' ')
    return cmd || '(sandboxed command)'
  }
  return server.url
}

export function authSummary(server: McpServerView) {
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
  if (server.authKind === 'oauth') return 'OAuth 2.1 (per-person)'
  return 'No auth'
}

export function effectLabel(effect: McpToolView['effect']) {
  if (effect === 'Read') return 'Read · auto'
  if (effect === 'Write') return 'Write · asks approval'
  return 'Destructive · asks every time'
}

export function toolEffectLabel(tool: McpToolView, server: McpServerView) {
  if (server.trust === 'untrusted') return 'Untrusted · asks every time'
  return effectLabel(tool.effect)
}

export function enabledToolCount(server: McpServerView) {
  return server.tools.filter((t) => t.enabled !== false).length
}

export function healthLabel(health?: McpServerHealthView) {
  switch (health?.status) {
    case 'open':
      return 'Backoff active'
    case 'half_open':
      return 'Recovering'
    case 'degraded':
      return 'Degraded'
    default:
      return 'Healthy'
  }
}

export const integrationsKey: InjectionKey<ReturnType<typeof useIntegrations>> = Symbol('integrations')

export function useIntegrations() {
  const queryClient = useQueryClient()
  const session = useSession()

  const pluginsQuery = useQuery({ queryKey: keys.plugins.all(), queryFn: listPlugins })
  const mcpQuery = useQuery({ queryKey: keys.mcp.all(), queryFn: listMcpServers })

  const plugins = computed(() => pluginsQuery.data.value ?? [])
  const mcpServers = computed(() => mcpQuery.data.value ?? [])

  const pluginError = shallowRef<string | null>(null)
  const mcpError = shallowRef<string | null>(null)
  const guideOpen = shallowRef(false)
  const lastSavedBanner = shallowRef<{ name: string; count: number } | null>(null)

  const formOpen = shallowRef(false)
  const catalogOpen = shallowRef(false)
  const catalogSearchInput = shallowRef('')
  const catalogSubmittedQuery = shallowRef('')
  const catalogSelectedSlug = shallowRef<{ name: string; slug: string } | null>(null)
  const selectedCatalogEntry = shallowRef<McpRegistryEntry | null>(null)
  const editingSlug = shallowRef<string | null>(null)
  const selectedPresetId = shallowRef<string | null>(null)
  const customSlugOpen = shallowRef(false)
  const jsonImporterOpen = shallowRef(false)
  const jsonSnippet = shallowRef('')
  const jsonError = shallowRef<string | null>(null)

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
    authKind: 'none' as 'none' | 'bearer' | 'header' | 'oauth',
    authHeaderName: 'X-API-Key',
    secret: '',
    oauthClientId: '',
    oauthScopes: '',
    command: 'npx',
    argsText: '',
    envRows: [] as EnvRow[],
    enabled: true,
    trust: '' as '' | 'trusted' | 'untrusted',
  })

  const expandedTools = shallowRef<Set<string>>(new Set())
  const confirmDelete = shallowRef<McpServerView | null>(null)
  const mcpVetReport = shallowRef<VettingReportView | null>(null)
  const mcpVetError = shallowRef<string | null>(null)
  const mcpVetConfigHashAtRun = shallowRef<string | null>(null)
  const mcpCriticalAck = ref(false)

  const mcpVetConfigHash = computed(() =>
    JSON.stringify({
      transport: form.transport,
      command: form.command.trim(),
      args: parseMcpArgs(form.argsText),
      url: form.url.trim(),
      authKind: form.authKind,
      authHeaderName: form.authKind === 'header' ? form.authHeaderName.trim() : '',
      trust: form.trust,
      env: form.envRows
        .filter((r) => r.key.trim().length > 0)
        .map((r) => ({ key: r.key.trim(), isSecret: r.isSecret, value: r.isSecret ? '' : r.value })),
    }),
  )

  function resetMcpVet() {
    mcpVetReport.value = null
    mcpVetError.value = null
    mcpVetConfigHashAtRun.value = null
    mcpCriticalAck.value = false
  }

  watch(mcpVetConfigHash, (next, prev) => {
    if (next !== prev && mcpCriticalAck.value) {
      mcpCriticalAck.value = false
    }
  })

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
    form.oauthClientId = ''
    form.oauthScopes = ''
    form.command = 'npx'
    form.argsText = ''
    form.envRows = []
    form.enabled = true
    form.trust = ''
    mcpError.value = null
    resetMcpVet()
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
    form.oauthClientId = server.oauth?.clientId ?? ''
    form.oauthScopes = server.oauth?.scopes ?? ''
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
    form.trust = server.trust
    mcpError.value = null
    resetMcpVet()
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
    const next = new Set(expandedTools.value)
    if (next.has(slug)) next.delete(slug)
    else next.add(slug)
    expandedTools.value = next
  }

  const parsedArgsPreview = computed(() => parseMcpArgs(form.argsText))

  const mcpErrorHint = computed(() => {
    const msg = mcpError.value
    if (!msg) return null
    if (/unable to open database|enoent|no such file|failed to read|package\.json/i.test(msg)) {
      return 'Sandboxed MCP servers run inside an isolated microVM where persistent files live under /workspace/... Make sure each argument is separated cleanly (space or new line), or for read-only DB servers like @database-mcp/sqlite, add --allow-write to Arguments or use :memory:.'
    }
    if (/\b401\b|\b403\b|unauthorized|forbidden/i.test(msg)) {
      return 'Verify your API key or custom header, or if installing a sandboxed package, check workspace network access in Infrastructure & Safety → Sandbox.'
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
      queryClient.invalidateQueries({ queryKey: keys.oauthClients.root() }),
      queryClient.invalidateQueries({ queryKey: keys.mailCal.root() }),
      ...(session.me ? [session.load(true).catch(() => undefined)] : []),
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

  const vetMcp = useMutation({
    mutationFn: async () => {
      const hashAtRun = mcpVetConfigHash.value
      const nonEmptyRows = form.envRows.filter((r) => r.key.trim().length > 0)
      // Strictly exclude form.secret and all secret EnvRow values from vetting payload.
      const secretEnvKeys = nonEmptyRows.filter((r) => r.isSecret).map((r) => r.key.trim())
      const plainEnv = Object.fromEntries(
        nonEmptyRows.filter((r) => !r.isSecret).map((r) => [r.key.trim(), r.value]),
      )
      const res = await vetMcpServer(
        form.transport === 'stdio'
          ? {
              name: form.name.trim() || effectiveSlug.value || 'mcp-server',
              transport: 'stdio',
              command: form.command.trim(),
              args: parseMcpArgs(form.argsText),
              plainEnv,
              secretEnvKeys,
              trust: form.trust || undefined,
              dryRun: true,
            }
          : {
              name: form.name.trim() || effectiveSlug.value || 'mcp-server',
              transport: 'http',
              url: form.url.trim(),
              authKind: form.authKind,
              authHeaderName: form.authKind === 'header' ? form.authHeaderName.trim() : null,
              trust: form.trust || undefined,
              dryRun: true,
            },
      )
      return { res, hashAtRun }
    },
    onMutate: () => {
      mcpVetError.value = null
    },
    onSuccess: ({ res, hashAtRun }) => {
      mcpVetReport.value = res
      mcpVetConfigHashAtRun.value = hashAtRun
      mcpVetError.value = null
      if (hasCriticalVettingSignal(res.disclosure, res)) {
        mcpCriticalAck.value = false
      }
    },
    onError: (err) => {
      mcpVetError.value = messageOf(err, 'Sandboxed dry-run failed.')
    },
  })

  const mcpVetState = computed<DryRunState>(() => {
    if (vetMcp.isPending.value) return 'running'
    if (mcpVetReport.value) {
      if (mcpVetConfigHashAtRun.value !== null && mcpVetConfigHashAtRun.value !== mcpVetConfigHash.value) {
        return 'stale'
      }
      return 'completed'
    }
    return 'idle'
  })

  const mcpHasCritical = computed(() =>
    hasCriticalVettingSignal(mcpVetReport.value?.disclosure, mcpVetReport.value)
    || (form.transport === 'http' && isCloudMetadataUrl(form.url)),
  )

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
              trust: form.trust as 'trusted' | 'untrusted',
            }
          : {
              name: form.name.trim(),
              transport: 'http',
              url: form.url.trim(),
              authKind: form.authKind,
              authHeaderName: form.authKind === 'header' ? form.authHeaderName.trim() : null,
              secret: form.authKind !== 'none' && form.secret !== '' ? form.secret : null,
              oauthClientId: form.authKind === 'oauth' && form.oauthClientId.trim() !== '' ? form.oauthClientId.trim() : null,
              oauthScopes: form.authKind === 'oauth' && form.oauthScopes.trim() !== '' ? form.oauthScopes.trim() : null,
              enabled: form.enabled,
              trust: form.trust as 'trusted' | 'untrusted',
            }
      return saveMcpServer(slug, payload)
    },
    onMutate: () => {
      mcpError.value = null
    },
    onSuccess: async (saved) => {
      await invalidateIntegrationDependents()
      const next = new Set(expandedTools.value)
      next.add(saved.slug)
      expandedTools.value = next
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

  const toggleMcpTool = useMutation({
    mutationFn: (vars: { slug: string; remoteName?: string; enabled: boolean; all?: boolean }) =>
      setMcpToolEnabled(vars.slug, { remoteName: vars.remoteName, enabled: vars.enabled, all: vars.all }),
    onMutate: () => {
      mcpError.value = null
    },
    onSuccess: async (updated, vars) => {
      await invalidateIntegrationDependents()
      if (vars.all) {
        toast.success(`${vars.enabled ? 'Enabled' : 'Disabled'} all tools on "${updated.name}".`)
      } else {
        toast.success(`${vars.remoteName} ${vars.enabled ? 'enabled' : 'disabled'}.`)
      }
    },
    onError: (err) => {
      const msg = messageOf(err, 'Could not update MCP tool.')
      mcpError.value = msg
      toast.error(msg)
    },
  })

  const reconnectMcp = useMutation({
    mutationFn: (slug: string) => reconnectMcpServer(slug),
    onMutate: () => {
      mcpError.value = null
    },
    onSuccess: async (updated) => {
      await invalidateIntegrationDependents()
      toast.success(`Reset connection health for "${updated.name}".`)
    },
    onError: (err) => {
      const msg = messageOf(err, 'Could not reconnect MCP server.')
      mcpError.value = msg
      toast.error(msg)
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
  const isMcpBusy = computed(
    () =>
      syncMcp.isPending.value
      || toggleMcp.isPending.value
      || toggleMcpTool.isPending.value
      || reconnectMcp.isPending.value
      || removeMcp.isPending.value,
  )
  const selectedPresetDescription = computed(() => selectedPreset.value?.description ?? null)

  function isToolsExpanded(slug: string) {
    return expandedTools.value.has(slug)
  }

  const canSubmitMcp = computed(() => {
    if (saveMcp.isPending.value) return false
    if (mcpHasCritical.value && !mcpCriticalAck.value) return false
    if (effectiveSlug.value.length < 2) return false
    if (form.name.trim().length === 0) return false
    if (form.trust !== 'trusted' && form.trust !== 'untrusted') return false
    if (form.transport === 'stdio') return form.command.trim().length > 0
    if (form.url.trim().length === 0) return false
    if (form.authKind === 'header' && form.authHeaderName.trim().length === 0) return false
    return true
  })

  return {
    plugins,
    pluginsPending,
    pluginsLoadError,
    pluginError,
    isTogglingPlugin,
    runTogglePlugin: (plugin: PluginListing) => togglePlugin.mutate(plugin),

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
    mcpVetReport,
    mcpVetError,
    mcpVetState,
    mcpCriticalAck,
    runVetMcp: () => vetMcp.mutate(),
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
    submitMcp: () => {
      if (form.trust !== 'trusted' && form.trust !== 'untrusted') {
        mcpError.value = 'Choose a trust level before saving.'
        return
      }
      saveMcp.mutate()
    },
    runSyncMcp: (slug: string) => syncMcp.mutate(slug),
    runToggleMcp: (server: McpServerView) => toggleMcp.mutate(server),
    runToggleMcpTool: (slug: string, remoteName: string, enabled: boolean) =>
      toggleMcpTool.mutate({ slug, remoteName, enabled }),
    runToggleAllMcpTools: (slug: string, enabled: boolean) =>
      toggleMcpTool.mutate({ slug, enabled, all: true }),
    runReconnectMcp: (slug: string) => reconnectMcp.mutate(slug),
    runRemoveMcp: (slug: string) => removeMcp.mutate(slug),
    toggleToolsExpanded,
    isToolsExpanded,
  }
}
