import { api } from '@/shared/api/client'

export type PluginListing = {
  id: string
  name: string
  description: string
  enabled: boolean
  toolNames: string[]
  connectionKindIds: string[]
}

export type McpToolView = {
  remoteName: string
  toolName: string
  description: string
  effect: 'Read' | 'Write' | 'Destructive'
}

export type McpEnvEntryView = {
  key: string
  value: string | null
  isSecret: boolean
}

export type McpServerView = {
  slug: string
  name: string
  transport: 'http' | 'stdio'
  url: string
  enabled: boolean
  authKind: 'none' | 'bearer' | 'header'
  authHeaderName: string | null
  hasSecret: boolean
  command: string | null
  args: string[]
  envKeys: string[]
  envEntries?: McpEnvEntryView[]
  lastSyncedAt: string | null
  lastSyncError: string | null
  tools: McpToolView[]
}

export type McpServerInput = {
  name: string
  transport?: 'http' | 'stdio'
  url?: string | null
  authKind?: 'none' | 'bearer' | 'header'
  authHeaderName?: string | null
  secret?: string | null
  command?: string | null
  args?: string[]
  env?: Record<string, string | null>
  plainEnv?: Record<string, string>
  enabled?: boolean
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

export const deleteMcpServer = (slug: string) =>
  api<void>(`/api/admin/mcp/${encodeURIComponent(slug)}`, {
    method: 'DELETE',
  })

export const searchMcpRegistry = (q?: string, limit = 12) => {
  const params = new URLSearchParams()
  if (q && q.trim() !== '') params.set('q', q.trim())
  if (limit !== 12) params.set('limit', String(limit))
  const qs = params.toString()
  return api<McpRegistrySearchResult>(`/api/admin/mcp/registry${qs ? `?${qs}` : ''}`)
}
