import { api, ApiError } from '@/shared/api/client'
import type { SkillVettingView } from '@/shared/types/vetting'

/** One skill as a list row. `reach` is `room` (one conversation) or `library` (shared across assigned agents). */
export type SkillRow = {
  id: string
  name: string
  description: string
  reach: 'room' | 'library'
  roomId?: string | null
  roomName: string | null
  private: boolean
  imported?: boolean
  version: number
  lastChangeAt: string
  canShare: boolean
  canDelete: boolean
  canEdit: boolean
  /** The version last shared, while a shared copy of its name is there and the reader may see it. */
  sharedVersion: number | null
  allAgents?: boolean
  sharedAgents?: string[]
  sharingRevision?: number
  matchesWiderCopy?: boolean
  canManageSharing?: boolean
  useCount?: number
  frictionUseCount?: number
  lastUsedAt?: string | null
}

export type SkillChange = {
  changeId: string
  kind: string
  by: string
  personName: string | null
  at: string
  number: number
  undone: boolean
  canUndo: boolean
}

/** One recent change of an agent's skills, as the reader may see it. */
export type RecentSkillChange = SkillChange & { skillId: string; name: string; evidence: string; citedLine: string | null; replacedCorrection: boolean }
/** `newest` is the newest thing `unread` counts: what reading the page marks as seen. */
export type SkillChanges = {
  changes: RecentSkillChange[]
  ready: { skillId: string; name: string; version: number }[]
  unread: number
  newest: string | null
}

export type SkillList = { skills: SkillRow[]; hiddenCount: number; bundled: { name: string; description: string }[] }

export type SkillDetail = {
  row: SkillRow
  body: string
  files: { path: string; bytes: number }[]
  history: SkillChange[]
}

export type SkillVersion = { number: number; name: string; description: string; body: string; files: { path: string; text: string }[] }

/** What a person changed; what is absent stays as it is. `version` is the one they opened. */
export type SkillEdit = { version: number; description?: string; body?: string; files?: { path: string; text: string }[] }

export type SkillImported = { skillId: string; name: string; version: number; dropped: string[] }

export type SkillCreated = { skillId: string; name: string; version: number }

export type CreateSkillRequest = {
  name: string
  description: string
  body: string
  files?: { path: string; text: string }[]
  scope?: 'library' | 'room'
  roomId?: string
}

export type CreateSharedSkillRequest = {
  name: string
  description: string
  body: string
  files?: { path: string; text: string }[]
  allAgents: boolean
  sharedAgents?: string[]
}

export type ShareSkillRequest = {
  version: number
  expectedTargetVersion?: number | null
  allAgents?: boolean | null
  sharedAgents?: string[] | null
}

export type UpdateSkillSharingRequest = {
  sharingRevision: number
  allAgents: boolean
  sharedAgents?: string[] | null
}

export type UpdateSkillSharingResponse = {
  skillId: string
  sharingRevision: number
  allAgents: boolean
  sharedAgents: string[]
}

const skill = (id: string) => `/api/skills/${encodeURIComponent(id)}`

export const exportSkillUrl = (id: string, format: 'md' | 'zip' = 'md') => `${skill(id)}/export?format=${format}`

async function parseImportResponse(response: Response): Promise<SkillImported> {
  if (!response.ok) {
    let message = response.statusText || `Request failed (${response.status})`
    let title: string | undefined
    try {
      const problem = (await response.json()) as { title?: string; detail?: string }
      title = problem.title
      message = problem.detail || problem.title || message
    } catch {
      // no JSON body
    }
    throw new ApiError(response.status, message, title)
  }
  return (await response.json()) as SkillImported
}

export async function importSkill(
  agent: string,
  file: File,
  options: { scope?: 'library' | 'room'; roomId?: string } = {},
): Promise<SkillImported> {
  const form = new FormData()
  form.append('file', file)
  if (options.scope) form.append('scope', options.scope)
  if (options.roomId) form.append('roomId', options.roomId)

  const response = await fetch(`/api/agents/${encodeURIComponent(agent)}/skills/import`, {
    method: 'POST',
    credentials: 'include',
    body: form,
  })
  return parseImportResponse(response)
}

export async function importSharedSkill(
  file: File,
  options: { allAgents: boolean; sharedAgents?: string[] },
): Promise<SkillImported> {
  const form = new FormData()
  form.append('file', file)
  form.append('allAgents', options.allAgents ? 'true' : 'false')
  if (!options.allAgents && options.sharedAgents?.length) {
    for (const id of options.sharedAgents) form.append('sharedAgents', id)
  }

  const response = await fetch('/api/skills/shared/import', {
    method: 'POST',
    credentials: 'include',
    body: form,
  })
  return parseImportResponse(response)
}

async function parseVetResponse(response: Response): Promise<SkillVettingView> {
  if (!response.ok) {
    let message = response.statusText || `Request failed (${response.status})`
    let title: string | undefined
    try {
      const problem = (await response.json()) as { title?: string; detail?: string }
      title = problem.title
      message = problem.detail || problem.title || message
    } catch {
      // no JSON body
    }
    throw new ApiError(response.status, message, title)
  }
  return (await response.json()) as SkillVettingView
}

export async function vetSkill(
  agent: string,
  file: File,
  options: { dryRun?: boolean; scope?: 'library' | 'room'; roomId?: string } = {},
): Promise<SkillVettingView> {
  const form = new FormData()
  form.append('file', file)
  if (options.scope) form.append('scope', options.scope)
  if (options.roomId) form.append('roomId', options.roomId)
  const dryRun = options.dryRun ? 'true' : 'false'

  const response = await fetch(`/api/agents/${encodeURIComponent(agent)}/skills/vet?dryRun=${dryRun}`, {
    method: 'POST',
    credentials: 'include',
    body: form,
  })
  return parseVetResponse(response)
}

export async function vetSharedSkill(file: File, dryRun = false): Promise<SkillVettingView> {
  const form = new FormData()
  form.append('file', file)

  const response = await fetch(`/api/skills/shared/vet?dryRun=${dryRun ? 'true' : 'false'}`, {
    method: 'POST',
    credentials: 'include',
    body: form,
  })
  return parseVetResponse(response)
}

export const listSkills = (agent: string) => api<SkillList>(`/api/agents/${encodeURIComponent(agent)}/skills`)
export const listSharedSkills = () => api<SkillList>('/api/skills/shared')
/** Thirty days, which is what the unread count covers. */
export const listSkillChanges = (agent: string) => api<SkillChanges>(`/api/agents/${encodeURIComponent(agent)}/skills/changes?days=30`)
export const markSkillsSeen = (agent: string, through: string) => api(`/api/agents/${encodeURIComponent(agent)}/skills/seen`, { method: 'POST', body: { through } })
export const listSkillsUnread = () => api<{ agent: string; agentName: string; count: number }[]>('/api/skills/unread')
export const getSkill = (id: string) => api<SkillDetail>(skill(id))
export const getSkillVersion = (id: string, number: number) => api<SkillVersion>(`${skill(id)}/versions/${number}`)
export const undoSkillChange = (change: string) => api(`/api/skill-changes/${encodeURIComponent(change)}/undo`, { method: 'POST' })
export const shareSkill = (id: string, bodyOrVersion: number | ShareSkillRequest) =>
  api<{ skillId: string }>(`${skill(id)}/share`, {
    method: 'POST',
    body: typeof bodyOrVersion === 'number' ? { version: bodyOrVersion } : bodyOrVersion,
  })
export const updateSkillSharing = (id: string, body: UpdateSkillSharingRequest) =>
  api<UpdateSkillSharingResponse>(`${skill(id)}/sharing`, { method: 'PUT', body })
export const editSkill = (id: string, edit: SkillEdit) => api(skill(id), { method: 'PUT', body: edit })
export const deleteSkill = (id: string) => api(skill(id), { method: 'DELETE' })
export const createSkill = (agent: string, body: CreateSkillRequest) =>
  api<SkillCreated>(`/api/agents/${encodeURIComponent(agent)}/skills`, { method: 'POST', body })
export const createSharedSkill = (body: CreateSharedSkillRequest) =>
  api<SkillCreated>('/api/skills/shared', { method: 'POST', body })
