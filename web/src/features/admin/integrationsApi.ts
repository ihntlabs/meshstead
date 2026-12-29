import { api } from '@/shared/api/client'
import type { VettingReportView } from '@/shared/types/vetting'

export type PluginListing = {
  id: string
  name: string
  description: string
  category: string
  enabled: boolean
  toolNames: string[]
  connectionKindIds: string[]
  oauthAppIds: string[]
}

export type McpToolView = {
  remoteName: string
  toolName: string
  description: string
  effect: 'Read' | 'Write' | 'Destructive'
  enabled: boolean
  readOnlyHint?: boolean
  destructiveHint?: boolean
  uiResourceUri?: string | null
  modelVisible?: boolean
  appVisible?: boolean
  downgradedFromDestructive?: boolean
}

export type McpServerHealthView = {
  status: 'healthy' | 'degraded' | 'open' | 'half_open'
  consecutiveTrips: number
  recentFailures: number
  nextRetryAt: string | null
  lastError: string | null
  lastSuccessAt: string | null
}

export type McpEnvEntryView = {
  key: string
  value: string | null
  isSecret: boolean
}

export type McpOAuthConfigView = {
  issuer?: string | null
  clientId?: string | null
  scopes?: string | null
  hasClientSecret: boolean
  dynamicallyRegistered: boolean
}

export type McpServerView = {
  slug: string
  name: string
  transport: 'http' | 'stdio'
  url: string
  enabled: boolean
  trust: 'trusted' | 'untrusted'
  authKind: 'none' | 'bearer' | 'header' | 'oauth'
  authHeaderName: string | null
  hasSecret: boolean
  command: string | null
  args: string[]
  envKeys: string[]
  envEntries?: McpEnvEntryView[]
  lastSyncedAt: string | null
  lastSyncError: string | null
  tools: McpToolView[]
  health?: McpServerHealthView
  oauth?: McpOAuthConfigView | null
}

export type McpServerInput = {
  name: string
  transport?: 'http' | 'stdio'
  url?: string | null
  authKind?: 'none' | 'bearer' | 'header' | 'oauth'
  authHeaderName?: string | null
  secret?: string | null
  command?: string | null
  args?: string[]
  env?: Record<string, string | null>
  plainEnv?: Record<string, string>
  enabled?: boolean
  trust?: 'trusted' | 'untrusted'
  oauthClientId?: string | null
  oauthScopes?: string | null
}

export type McpRegistryEnvVar = {
  key: string
  isSecret: boolean
  description?: string | null
  isRequired?: boolean
  defaultValue?: string | null
}

export type McpRegistryEntry = {
  id: string
  name: string
  slug: string
  description: string
  transport: 'http' | 'stdio'
  url: string | null
  command: string | null
  args: string[]
  authKind: 'none' | 'bearer' | 'header'
  authHeaderName: string | null
  envKeys: string[]
  envVars?: McpRegistryEnvVar[]
  repositoryUrl: string | null
  source: string
  websiteUrl?: string | null
  authHint?: string | null
}

export type McpRegistrySearchResult = {
  items: McpRegistryEntry[]
  warning: string | null
}

export const listPlugins = () => api<PluginListing[]>('/api/admin/plugins')

export const setPluginEnabled = (id: string, enabled: boolean) =>
  api<PluginListing>(`/api/admin/plugins/${encodeURIComponent(id)}`, {
    method: 'PUT',
    body: { enabled },
  })

export const listMcpServers = () => api<McpServerView[]>('/api/admin/mcp')

export const saveMcpServer = (slug: string, input: McpServerInput) =>
  api<McpServerView>(`/api/admin/mcp/${encodeURIComponent(slug)}`, {
    method: 'PUT',
    body: input,
  })

export const syncMcpServer = (slug: string) =>
  api<McpServerView>(`/api/admin/mcp/${encodeURIComponent(slug)}/sync`, {
    method: 'POST',
  })

export const setMcpServerEnabled = (slug: string, enabled: boolean) =>
  api<McpServerView>(`/api/admin/mcp/${encodeURIComponent(slug)}/enabled`, {
    method: 'PUT',
    body: { enabled },
  })

export const setMcpToolEnabled = (slug: string, body: { remoteName?: string; enabled: boolean; all?: boolean }) =>
  api<McpServerView>(`/api/admin/mcp/${encodeURIComponent(slug)}/tools/enabled`, {
    method: 'PUT',
    body,
  })

export const reconnectMcpServer = (slug: string) =>
  api<McpServerView>(`/api/admin/mcp/${encodeURIComponent(slug)}/reconnect`, {
    method: 'POST',
  })

export const deleteMcpServer = (slug: string) =>
  api<void>(`/api/admin/mcp/${encodeURIComponent(slug)}`, {
    method: 'DELETE',
  })

export type VetMcpServerInput = {
  name: string
  transport: 'http' | 'stdio'
  url?: string | null
  authKind?: 'none' | 'bearer' | 'header' | 'oauth'
  authHeaderName?: string | null
  command?: string | null
  args?: string[]
  plainEnv?: Record<string, string>
  secretEnvKeys?: string[]
  trust?: 'trusted' | 'untrusted'
  dryRun?: boolean
}

export const searchMcpRegistry = (q?: string, limit = 12) => {
  const params = new URLSearchParams()
  if (q && q.trim() !== '') params.set('q', q.trim())
  if (limit !== 12) params.set('limit', String(limit))
  const qs = params.toString()
  return api<McpRegistrySearchResult>(`/api/admin/mcp/registry${qs ? `?${qs}` : ''}`)
}

/** Never accepts secret token or secret env values — vetting uses synthetic decoy secrets only. */
export const vetMcpServer = (input: VetMcpServerInput) =>
  api<VettingReportView>('/api/admin/mcp/vet', {
    method: 'POST',
    body: {
      name: input.name,
      transport: input.transport,
      url: input.url ?? null,
      authKind: input.authKind ?? 'none',
      authHeaderName: input.authHeaderName ?? null,
      command: input.command ?? null,
      args: input.args ?? [],
      plainEnv: input.plainEnv ?? {},
      secretEnvKeys: input.secretEnvKeys ?? [],
      trust: input.trust ?? 'untrusted',
      dryRun: input.dryRun ?? true,
    },
  })
