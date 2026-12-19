import { api } from '@/shared/api/client'

export type BrowserProfileScopeKind = 'Personal' | 'Job'

export type BrowserProfileView = {
  id: string
  scopeKind: BrowserProfileScopeKind
  agentId: string | null
  agentName: string | null
  jobId: string | null
  jobName: string | null
  domains: string[]
  cookieCount: number
  originCount: number
  createdAt: string
  updatedAt: string
  lastUsedAt: string | null
}

export type ThreadBrowserSessionStatusView = {
  privateEligible: boolean
  secretKeyConfigured: boolean
  profile: BrowserProfileView | null
  recordingActive: boolean
  recordedStepCount: number
  maskedFieldCount: number
}

export type BrowserRecordingStateView = {
  active: boolean
  stepCount: number
  maskedFieldCount: number
  startedAt: string | null
}

export type CompiledBrowserSkillDraft = {
  name: string
  description: string
  body: string
  markdown: string
  stepCount: number
  maskedFieldCount: number
  hosts: string[]
}

export const listBrowserProfiles = () =>
  api<BrowserProfileView[]>('/api/me/browser-profiles')

export const wipeBrowserProfile = (profileId: string) =>
  api<void>(`/api/me/browser-profiles/${encodeURIComponent(profileId)}`, {
    method: 'DELETE',
  })
