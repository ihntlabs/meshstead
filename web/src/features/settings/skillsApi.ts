import { api } from '@/shared/api/client'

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

export type SkillList = { skills: SkillRow[]; hiddenCount: number; bundled: { name: string; description: string }[] }

export type SkillDetail = {
  row: SkillRow
  body: string
  note: string
  files: { path: string; bytes: number }[]
  history: SkillChange[]
}

export type SkillVersion = { number: number; name: string; description: string; body: string; files: { path: string; text: string }[] }

const skill = (id: string) => `/api/skills/${encodeURIComponent(id)}`

export const listSkills = (agent: string) => api<SkillList>(`/api/agents/${encodeURIComponent(agent)}/skills`)
export const getSkill = (id: string) => api<SkillDetail>(skill(id))
export const getSkillVersion = (id: string, number: number) => api<SkillVersion>(`${skill(id)}/versions/${number}`)
export const undoSkillChange = (change: string) => api(`/api/skill-changes/${encodeURIComponent(change)}/undo`, { method: 'POST' })
export const shareSkill = (id: string, version: number) => api(`${skill(id)}/share`, { method: 'POST', body: { version } })
export const deleteSkill = (id: string) => api(skill(id), { method: 'DELETE' })
