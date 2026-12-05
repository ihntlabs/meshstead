import { api, ApiError } from '@/shared/api/client'

/** One skill as a list row. `reach` is `room` (one conversation) or `agent` (every chat of the agent). */
export type SkillRow = {
  id: string
  name: string
  description: string
  reach: 'room' | 'agent'
  roomName: string | null
  private: boolean
  version: number
  lastChangeAt: string
  canShare: boolean
  canDelete: boolean
  canEdit: boolean
  /** The version last shared, while a shared copy of its name is there and the reader may see it. */
  sharedVersion: number | null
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

const skill = (id: string) => `/api/skills/${encodeURIComponent(id)}`

export const exportSkillUrl = (id: string, format: 'md' | 'zip' = 'md') => `${skill(id)}/export?format=${format}`

export async function importSkill(
  agent: string,
  file: File,
  options: { scope?: 'agent' | 'room'; roomId?: string } = {},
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

export const listSkills = (agent: string) => api<SkillList>(`/api/agents/${encodeURIComponent(agent)}/skills`)
/** Thirty days, which is what the unread count covers. */
export const listSkillChanges = (agent: string) => api<SkillChanges>(`/api/agents/${encodeURIComponent(agent)}/skills/changes?days=30`)
export const markSkillsSeen = (agent: string, through: string) => api(`/api/agents/${encodeURIComponent(agent)}/skills/seen`, { method: 'POST', body: { through } })
export const listSkillsUnread = () => api<{ agent: string; agentName: string; count: number }[]>('/api/skills/unread')
export const getSkill = (id: string) => api<SkillDetail>(skill(id))
export const getSkillVersion = (id: string, number: number) => api<SkillVersion>(`${skill(id)}/versions/${number}`)
export const undoSkillChange = (change: string) => api(`/api/skill-changes/${encodeURIComponent(change)}/undo`, { method: 'POST' })
export const shareSkill = (id: string, version: number) => api(`${skill(id)}/share`, { method: 'POST', body: { version } })
export const editSkill = (id: string, edit: SkillEdit) => api(skill(id), { method: 'PUT', body: edit })
export const deleteSkill = (id: string) => api(skill(id), { method: 'DELETE' })
