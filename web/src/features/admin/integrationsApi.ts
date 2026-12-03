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
  enabled?: boolean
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
