export type AuthorKind = 'Person' | 'Agent'
export type RoomKind = 'Private' | 'Group'

export type ChatMessage = {
  messageId: string
  threadId: string
  authorKind: AuthorKind
  authorId: string
  authorName: string
  text: string
  at: string
  turnId: string | null
}

export type Room = { id: string; kind: RoomKind; name: string; agents: string[]; people: string[] }
/** An agent listening in a thread until `expiresAt` (unless it's named again or posts). */
export type Listening = { agent: string; expiresAt: string }
export type Thread = { id: string; title: string; startedAt: string; listening: Listening[] }
export type ListeningChangedEvent = { threadId: string; listening: Listening[] }
export type PersonSummary = { id: string; displayName: string; role: 'Admin' | 'Member' | 'Guest' }
export type AgentSummary = { id: string; displayName: string; soul?: string; provider?: string; model?: string; tools?: string[]; contextWindow?: number | null }

export type TurnStartedEvent = { turnId: string; threadId: string; agent: string }
export type TurnDeltaEvent = { turnId: string; text: string }
export type TurnCompletedEvent = { turnId: string }
/** `detail` is the provider's own error; the server sends it to admins only. */
export type TurnFailedEvent = { turnId: string; message: string; detail?: string }

export type TimelineItem =
  | { kind: 'message'; key: string; message: ChatMessage }
  | { kind: 'typing'; key: string; turnId: string; agentName: string; text: string }
  | { kind: 'failed'; key: string; turnId: string; message: string; detail?: string }
