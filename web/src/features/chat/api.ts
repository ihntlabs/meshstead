import { api } from '@/shared/api/client'
import type { AgentSummary, ChatMessage, PersonSummary, Room, Thread } from './types'

export const listRooms = () => api<Room[]>('/api/rooms')
export const listPeople = () => api<PersonSummary[]>('/api/people')
export const listAgents = () => api<AgentSummary[]>('/api/agents')
export const openPrivateRoom = (agentId: string) => api<{ roomId: string }>(`/api/agents/${encodeURIComponent(agentId)}/private-room`, { method: 'POST' })
export const listThreads = (roomId: string) => api<Thread[]>(`/api/rooms/${roomId}/threads`)
export const startThread = (roomId: string, title: string) => api<{ threadId: string }>(`/api/rooms/${roomId}/threads`, { method: 'POST', body: { title } })
export const readMessages = (threadId: string, last = 100) => api<ChatMessage[]>(`/api/threads/${threadId}/messages?last=${last}`)
export const sendAway = (threadId: string, agentId: string) =>
  api(`/api/threads/${threadId}/agents/${encodeURIComponent(agentId)}/send-away`, { method: 'POST' })
export const postMessage = (threadId: string, text: string) => api<{ messageId: string }>(`/api/threads/${threadId}/messages`, { method: 'POST', body: { text } })
