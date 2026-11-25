import { api } from '@/shared/api/client'

/** One thing agents remember about the signed-in person. */
export type Memory = { id: string; text: string; agent: string; at: string }

export const listMemories = () => api<Memory[]>('/api/me/memories')

export const editMemory = (id: string, text: string) =>
  api<Memory>(`/api/me/memories/${encodeURIComponent(id)}`, { method: 'PUT', body: { text } })

export const forgetMemory = (id: string) => api(`/api/me/memories/${encodeURIComponent(id)}`, { method: 'DELETE' })
