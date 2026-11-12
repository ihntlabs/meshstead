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
export type AgentSummary = { id: string; displayName: string; soul?: string; provider?: string; model?: string; tools?: string[]; contextWindow?: number | null; commandSeconds?: number | null }

export type TurnStartedEvent = { turnId: string; threadId: string; agent: string }
export type TurnDeltaEvent = { turnId: string; text: string }
export type TurnCompletedEvent = { turnId: string }
/** `detail` is the provider's own error; the server sends it to admins only. */
export type TurnFailedEvent = { turnId: string; message: string; detail?: string }

export type Approval = { turnId: string; callId: string; agent: string; tool: string; arguments: string; reason: string; owner: string; ownerName: string; target: 'person' | 'room' | 'circle'; canApprove: boolean; canDeny: boolean; requestedAt: string; expiresAt: string }
export type ApprovalRequestedEvent = Approval & { threadId: string }
export type ApprovalResolvedEvent = { threadId: string; turnId: string; callId: string; granted: boolean; reason: string; by: string | null; byName: string | null }
/** Sent to the owner when someone else (an admin) decided their approval. */
export type ApprovalDecidedForYouEvent = { threadId: string; tool: string; granted: boolean; byName: string }
export type ToolStartedEvent = { threadId: string; turnId: string; callId: string; tool: string }
export type ToolFinishedEvent = { threadId: string; turnId: string; callId: string; outcome: 'Succeeded' | 'Failed' | 'Refused' | 'Denied' }
export type TurnResetEvent = { turnId: string }

export type TimelineItem =
  | { kind: 'message'; key: string; message: ChatMessage }
  | { kind: 'approval'; key: string; approval: Approval }
  | { kind: 'typing'; key: string; turnId: string; agentName: string; text: string; narration: string[]; tool?: string; waiting?: 'you' | 'someone' }
  | { kind: 'failed'; key: string; turnId: string; message: string; detail?: string }
