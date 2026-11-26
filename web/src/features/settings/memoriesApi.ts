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

export type LearnedFrom = { kind: 'private' | 'room' | 'deleted'; roomId: string; roomName: string; threadId: string }

/** One fact an agent learned from a chat the signed-in person may currently read. */
export type LearnedMemory = { id: string; text: string; agent: string; at: string; from: LearnedFrom }

export const listLearned = () => api<LearnedMemory[]>('/api/me/learned')

export const forgetLearned = (id: string) => api(`/api/me/learned/${encodeURIComponent(id)}`, { method: 'DELETE' })
