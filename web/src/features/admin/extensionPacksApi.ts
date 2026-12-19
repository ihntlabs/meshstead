import { api } from '@/shared/api/client'
import type { CapabilityDisclosureView, DisclosureRiskLevel, VettingReportView } from '@/shared/types/vetting'

export type ExtensionCapabilitiesView = {
  hasStdioCommands: boolean
  hasSkillScripts: boolean
  networkHosts: string[]
  requiredSecretKeys: string[]
  scriptPaths: string[]
  riskLevel?: DisclosureRiskLevel
  hasHiddenUnicode?: boolean
}

export type ExtensionPackServerSummary = {
  slug: string
  name: string
  transport: string
  url: string | null
  command: string | null
  args: string[]
  authKind: string
  authHeaderName: string | null
  secretEnvKeys: string[]
  requiresAuthSecret: boolean
  plainEnv: { key: string; value: string | null; isSecret: boolean }[]
  alreadyExists: boolean
}

export type ExtensionPackSkillSummary = {
  name: string
  description: string
  fileCount: number
  hasScripts: boolean
  scriptPaths: string[]
  dropped: string[]
  alreadyExists: boolean
}

export type ExtensionPackView = {
  slug: string
  name: string
  version: string
  description: string
  author: string | null
  homepage: string | null
  category: string
  sourceKind: string
  enabled: boolean
  mcpServerSlugs: string[]
  toolCount: number
  mcpAppCount: number
  skillIds: string[]
  skillNames: string[]
  capabilities: ExtensionCapabilitiesView
  installedAt: string
  updatedAt: string
}

export type ExtensionPackCatalogItemView = {
  slug: string
  name: string
  version: string
  description: string
  author: string | null
  homepage: string | null
  category: string
  installed: boolean
  mcpServers: ExtensionPackServerSummary[]
  skills: ExtensionPackSkillSummary[]
  capabilities: ExtensionCapabilitiesView
  warnings: string[]
  disclosure?: CapabilityDisclosureView | null
}

export type ExtensionPackPreviewView = {
  slug: string
  name: string
  version: string
  description: string
  author: string | null
  homepage: string | null
  category: string
  sourceKind: string
  packAlreadyInstalled: boolean
  mcpServers: ExtensionPackServerSummary[]
  skills: ExtensionPackSkillSummary[]
  capabilities: ExtensionCapabilitiesView
  warnings: string[]
  disclosure?: CapabilityDisclosureView | null
}

export type ExtensionPackInstallOptions = {
  catalogSlug?: string
  manifestJson?: string
  trust?: 'trusted' | 'untrusted'
  allAgents?: boolean
  sharedAgents?: string[]
  serverSecrets?: Record<string, string>
  serverEnvSecrets?: Record<string, Record<string, string>>
  serverPlainEnv?: Record<string, Record<string, string>>
}

export const listExtensionPacks = () => api<ExtensionPackView[]>('/api/admin/extension-packs')

export const listExtensionPackCatalog = () =>
  api<ExtensionPackCatalogItemView[]>('/api/admin/extension-packs/catalog')

export const previewExtensionPackJson = (input: { catalogSlug?: string; manifestJson?: string }) =>
  api<ExtensionPackPreviewView>('/api/admin/extension-packs/preview', { method: 'POST', body: input })

export const previewExtensionPackZip = (file: File) => {
  const form = new FormData()
  form.append('file', file)
  return api<ExtensionPackPreviewView>('/api/admin/extension-packs/preview', { method: 'POST', body: form })
}

/** Never accepts serverSecrets or serverEnvSecrets — vetting runs with decoy secrets only. */
export const vetExtensionPackJson = (input: { catalogSlug?: string; manifestJson?: string; dryRun?: boolean }) => {
  const dryRun = input.dryRun ?? true
  return api<VettingReportView>(`/api/admin/extension-packs/vet?dryRun=${dryRun ? 'true' : 'false'}`, {
    method: 'POST',
    body: {
      ...(input.catalogSlug ? { catalogSlug: input.catalogSlug } : {}),
      ...(input.manifestJson ? { manifestJson: input.manifestJson } : {}),
      dryRun,
    },
  })
}

export const vetExtensionPackZip = (file: File, dryRun = true) => {
  const form = new FormData()
  form.append('file', file)
  return api<VettingReportView>(`/api/admin/extension-packs/vet?dryRun=${dryRun ? 'true' : 'false'}`, {
    method: 'POST',
    body: form,
  })
}

export const installExtensionPackJson = (options: ExtensionPackInstallOptions) =>
  api<ExtensionPackView>('/api/admin/extension-packs/install', { method: 'POST', body: options })

export const installExtensionPackZip = (file: File, options: ExtensionPackInstallOptions) => {
  const form = new FormData()
  form.append('file', file)
  form.append('options', JSON.stringify(options))
  return api<ExtensionPackView>('/api/admin/extension-packs/install', { method: 'POST', body: form })
}

export const setExtensionPackEnabled = (slug: string, enabled: boolean) =>
  api<ExtensionPackView>(`/api/admin/extension-packs/${encodeURIComponent(slug)}/enabled`, {
    method: 'PUT',
    body: { enabled },
  })

export const deleteExtensionPack = (slug: string, removeSkills = true) =>
  api(`/api/admin/extension-packs/${encodeURIComponent(slug)}?removeSkills=${removeSkills ? 'true' : 'false'}`, {
    method: 'DELETE',
  })
