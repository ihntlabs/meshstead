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

export type LearnedFrom = { kind: 'private' | 'room' | 'deleted' | 'elsewhere'; roomId: string; roomName: string; threadId: string }

/** One fact an agent learned from a chat the signed-in person may currently read. */
export type LearnedMemory = { id: string; text: string; agent: string; at: string; from: LearnedFrom }

export const listLearned = () => api<LearnedMemory[]>('/api/me/learned')

export const forgetLearned = (id: string) => api(`/api/me/learned/${encodeURIComponent(id)}`, { method: 'DELETE' })

/** One thing agents know: a pinned note, or a learned fact with where it came from. */
/** `basic`: null when the signed-in person may not flip it, else whether it is shared in their rooms. */
export type KnownItem = { kind: 'note' | 'learned'; id: string; text: string; agent: string; allAgents: boolean; at: string; from: LearnedFrom | null; basic?: boolean | null }
export type KnownPage = { items: KnownItem[]; next: string | null }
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

/** Shares one of the signed-in person's own memories in their rooms (`true`), or keeps it private. */
export const setMemoryBasic = (id: string, basic: boolean) =>
  api(`/api/me/known/${encodeURIComponent(id)}/basic`, { method: 'PUT', body: { basic } })
