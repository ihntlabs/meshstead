import { api } from '@/shared/api/client'
import type { AgentSummary, Approval, ApprovalMode, ChatMessage, Checkpoint, PersonSummary, Room, Thread, TurnPart } from './types'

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
export const listFiles = (threadId: string) => api<TurnPart[]>(`/api/threads/${threadId}/files`)
export const artifactUrl = (threadId: string, artifactId: string) => `/api/threads/${threadId}/artifacts/${artifactId}`
export const listApprovals = (threadId: string) => api<Approval[]>(`/api/threads/${threadId}/approvals`)
export const grantApproval = (threadId: string, turnId: string, callId: string, mode: ApprovalMode = 'once') =>
  api(`/api/threads/${threadId}/approvals/${turnId}/${encodeURIComponent(callId)}/grant${mode === 'once' ? '' : `?mode=${mode}`}`, { method: 'POST' })
export const listCheckpoints = (threadId: string) => api<Checkpoint[]>(`/api/threads/${threadId}/checkpoints`)
export const undoCheckpoint = (threadId: string, turnId: string) =>
  api(`/api/threads/${threadId}/checkpoints/${turnId}/undo`, { method: 'POST' })
export const redoCheckpoint = (threadId: string, turnId: string) =>
  api(`/api/threads/${threadId}/checkpoints/${turnId}/redo`, { method: 'POST' })
export const denyApproval = (threadId: string, turnId: string, callId: string) =>
  api(`/api/threads/${threadId}/approvals/${turnId}/${encodeURIComponent(callId)}/deny`, { method: 'POST' })
