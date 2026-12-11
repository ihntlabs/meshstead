export type CardColumn = 'Backlog' | 'Ready' | 'InProgress' | 'InReview' | 'Blocked' | 'Done'

export type CardPriority = 'Low' | 'Medium' | 'High' | 'Urgent'

export type AssigneeKind = 'Agent' | 'Person'

export type CardDispatchStatus = 'Idle' | 'Queued' | 'Running' | 'WaitingApproval' | 'Failed' | 'WaitingSubagents'

export type BoardWorkflowSettings = {
  autoDispatch: boolean
  reviewerAgentId: string | null
  coordinatorAgentId: string | null
  maxConcurrentDispatches: number
  maxHandoffsPerCard: number
  denyAndCarryOn: boolean
  workflowRoomId: string | null
  allowCodeShip?: boolean
}

export type UpdateBoardSettingsInput = BoardWorkflowSettings

export const CARD_COLUMNS: readonly { id: CardColumn; label: string; description: string }[] = [
  { id: 'Backlog', label: 'Backlog', description: 'Ideas and upcoming work' },
  { id: 'Ready', label: 'Ready', description: 'Refined and ready to pick up' },
  { id: 'InProgress', label: 'In Progress', description: 'Actively being built' },
  { id: 'InReview', label: 'In Review', description: 'Awaiting review or QA' },
  { id: 'Blocked', label: 'Blocked', description: 'Waiting on a dependency or answer' },
  { id: 'Done', label: 'Done', description: 'Verified and complete' },
]

export const CARD_PRIORITIES: readonly CardPriority[] = ['Low', 'Medium', 'High', 'Urgent']

export type CardAssignee = {
  kind: AssigneeKind
  id: string
  displayName: string
}

export type AcceptanceCriterion = {
  id: string
  text: string
  checked: boolean
}

export type CardComment = {
  id: string
  authorKind: string
  authorId: string
  authorName: string
  body: string
  createdAt: string
}

export type CardAuditEntry = {
  id: string
  action: string
  actorKind: string
  actorId: string
  actorName: string
  summary: string
  at: string
}

export type WorkCard = {
  id: string
  boardId: string
  number: number
  title: string
  description: string
  column: CardColumn
  position: number
  priority: CardPriority
  labels: string[]
  acceptanceCriteria: AcceptanceCriterion[]
  assignee: CardAssignee | null
  blockedReason: string | null
  linkedRoomId: string | null
  linkedThreadId: string | null
  workspaceKey?: string | null
  dispatchStatus: CardDispatchStatus
  activeDispatchTurnId: string | null
  lastDispatchSummary: string | null
  dispatchedAt: string | null
  createdByKind: string
  createdById: string
  createdByName: string
  createdAt: string
  updatedAt: string
  comments: CardComment[]
  auditTrail: CardAuditEntry[]
}

export type BoardSummary = {
  id: string
  name: string
  description: string
  scope: string
  roomId: string | null
  columnCounts: Record<CardColumn, number>
  totalCards: number
  settings: BoardWorkflowSettings
  createdAt: string
  updatedAt: string
}

export type AssigneeOption = {
  kind: AssigneeKind
  id: string
  displayName: string
}

export type BoardRoomOption = {
  id: string
  name: string
}

export type BoardListResponse = {
  boards: BoardSummary[]
  assignees: AssigneeOption[]
  sharedRooms: BoardRoomOption[]
}

export type BoardDetail = {
  id: string
  name: string
  description: string
  scope: string
  roomId: string | null
  cards: WorkCard[]
  assignees: AssigneeOption[]
  createdAt: string
  updatedAt: string
}

export type CreateBoardInput = {
  name: string
  description?: string
  roomId?: string | null
}

export type CreateCardInput = {
  title: string
  description?: string
  column?: CardColumn
  priority?: CardPriority
  labels?: string[]
  acceptanceCriteria?: string[]
  assigneeId?: string | null
  assigneeKind?: AssigneeKind | null
}

export type AcceptanceCriterionInput = {
  id?: string | null
  text: string
  checked: boolean
}

export type UpdateCardInput = {
  title?: string
  description?: string
  priority?: CardPriority
  labels?: string[]
  criteria?: AcceptanceCriterionInput[]
}

export type MoveCardInput = {
  column: CardColumn
  position?: number
  reason?: string | null
}

export type AssignCardInput = {
  assigneeId: string | null
  assigneeKind?: AssigneeKind | null
}
