import { api } from '@/shared/api/client'

/** One thing agents remember about the signed-in person: for `agent` alone, or for all of theirs. */
export type Memory = { id: string; text: string; agent: string; allAgents: boolean; at: string }

export const listMemories = () => api<Memory[]>('/api/me/memories')

export const editMemory = (id: string, text: string) =>
  api<Memory>(`/api/me/memories/${encodeURIComponent(id)}`, { method: 'PUT', body: { text } })

/** Sends no text, so a page that is out of date does not undo an edit made elsewhere. */
export const shareMemory = (id: string, allAgents: boolean) =>
  api<Memory>(`/api/me/memories/${encodeURIComponent(id)}`, { method: 'PUT', body: { allAgents } })

export const forgetMemory = (id: string) => api(`/api/me/memories/${encodeURIComponent(id)}`, { method: 'DELETE' })

export type LearnedFrom = { kind: 'private' | 'room'; roomId: string; roomName: string; threadId: string }

/** One fact an agent learned from a chat the signed-in person may currently read. */
export type LearnedMemory = { id: string; text: string; agent: string; at: string; from: LearnedFrom }

export const listLearned = () => api<LearnedMemory[]>('/api/me/learned')

export const forgetLearned = (id: string) => api(`/api/me/learned/${encodeURIComponent(id)}`, { method: 'DELETE' })

/** Visible learned facts grouped by the person they are about. */
export type PersonCard = {
  personId: string
  displayName: string
  isSelf: boolean
  facts: LearnedMemory[]
}

export const listPeopleCards = (agent?: string) => {
  const query = new URLSearchParams()
  if (agent) query.set('agent', agent)
  const text = query.toString()
  return api<PersonCard[]>(`/api/me/people-cards${text ? `?${text}` : ''}`)
}

/** One thing agents know: a pinned note, or a learned fact with where it came from. */
export type KnownItem = { kind: 'note' | 'learned'; id: string; text: string; agent: string; allAgents: boolean; at: string; from: LearnedFrom | null }
export type KnownPage = { items: KnownItem[]; next: string | null; externalMemoryWithoutDeletion?: boolean }
export type KnownFilter = { q?: string; agent?: string; from?: string }

/** One page of what agents know that the signed-in person may see, newest first; pass the last page's `next` as `after`. */
export const listKnown = (filter: KnownFilter, after?: string | null) => {
  const query = new URLSearchParams()
  if (filter.q?.trim()) query.set('q', filter.q.trim())
  if (filter.agent) query.set('agent', filter.agent)
  if (filter.from) query.set('from', filter.from)
  if (after) query.set('after', after)
  const text = query.toString()
  return api<KnownPage>(`/api/me/known${text ? `?${text}` : ''}`)
}

export type MemoryImportFormat = 'auto' | 'json' | 'markdown' | 'text'
export type MemoryImportStatus = 'add' | 'duplicate' | 'too_long' | 'over_limit'

export type MemoryImportRequest = {
  content: string
  format?: MemoryImportFormat
  allAgents: boolean
  agentId?: string | null
  includeLearned?: boolean
}

export type MemoryImportPreviewItem = {
  text: string
  status: MemoryImportStatus
  agent: string
  allAgents: boolean
}

export type MemoryImportPreview = {
  totalCount: number
  addCount: number
  duplicateCount: number
  tooLongCount: number
  overLimitCount: number
  remainingCapacity: number
  items: MemoryImportPreviewItem[]
  truncated: boolean
}

export type MemoryImportResult = {
  addedCount: number
  duplicateCount: number
  tooLongCount: number
  overLimitCount: number
  remainingCapacity: number
  addedMemories: Memory[]
}

export const exportMemoriesUrl = (format: 'json' | 'markdown', includeLearned = false) => {
  const query = new URLSearchParams({ format })
  if (includeLearned) query.set('includeLearned', 'true')
  return `/api/me/memories/export?${query.toString()}`
}

export const previewMemoryImport = (request: MemoryImportRequest) =>
  api<MemoryImportPreview>('/api/me/memories/import/preview', { method: 'POST', body: request })

export const importMemories = (request: MemoryImportRequest) =>
  api<MemoryImportResult>('/api/me/memories/import', { method: 'POST', body: request })
