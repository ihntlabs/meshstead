/** `Job`: a scheduled job's message; its `authorName` is "Scheduled · {name}" and `job` says which of its messages it is. */
export type AuthorKind = 'Person' | 'Agent' | 'Job' | 'Process' | 'Subagent'
export type RoomKind = 'Private' | 'Shared' | 'Direct'
export type NotificationLevel = 'All' | 'MentionsOnly' | 'Muted'
export type PresenceStatus = 'online' | 'away' | 'offline'
export type ReasoningEffort = 'Low' | 'Medium' | 'High'
export type ReasoningEffortChoice = 'Auto' | ReasoningEffort

/** A job's message: its trigger (the instruction it runs), an output post, or a notice, and the job's name when it was posted. */
export type MessageJob = { part: 'Trigger' | 'Output' | 'Notice'; name: string }

export type AttachmentKind = 'Image' | 'Audio' | 'File'

export type MessageAttachment = {
  attachmentId: string
  fileName: string
  mediaType: string
  kind: AttachmentKind
  size: number
  fileExtension?: string | null
}

export type UploadedAttachment = MessageAttachment & {
  threadId: string
  createdAt: string
}

export type ComposerAttachment = {
  key: string
  file: File
  fileName: string
  mediaType: string
  kind: AttachmentKind
  size: number
  previewUrl: string | null
  attachmentId?: string
  uploading?: boolean
  error?: string | null
}

export type SupersedeKind = 'Regenerate' | 'EditResend'

export type MessageAttempt = {
  messageId: string
  turnId: string | null
  text: string
  at: string
  fallback?: string | null
  routingNote?: string | null
  attachments?: MessageAttachment[] | null
  reactions?: MessageReactionGroup[] | null
  superseded?: boolean
}

export type StoppedTurnInfo = {
  turnId: string
  agent: string
  agentName: string
}

export type ThreadBranchLink = {
  threadId: string
  title: string
  sourceMessageId: string
  at: string
}

/** `job`: set on a job's message only; absent from an older server. `fallback`: on an agent's reply that a backup model answered, the line saying so (e.g. "Answered with b: a hit its usage limit."); null or absent otherwise. `routingNote`: quiet auto-selected reasoning effort note. */
export type ChatMessage = {
  messageId: string
  threadId: string
  authorKind: AuthorKind
  authorId: string
  authorName: string
  text: string
  at: string
  turnId: string | null
  job?: MessageJob | null
  fallback?: string | null
  routingNote?: string | null
  attachments?: MessageAttachment[] | null
  inReplyTo?: string | null
  agentHop?: number
  editedAt?: string | null
  reactions?: MessageReactionGroup[] | null
  version?: number | null
  attempts?: MessageAttempt[] | null
  superseded?: boolean | null
  stoppedTurns?: StoppedTurnInfo[] | null
  fallbackReplies?: ChatMessage[] | null
}

export type MessageReactor = { kind: AuthorKind; id: string; name: string }
export type MessageReactionGroup = { emoji: string; reactors: MessageReactor[] }
export type MessageReactionsChangedEvent = { messageId: string; threadId: string; reactions: MessageReactionGroup[] }

export type MessageEditedEvent = {
  messageId: string
  threadId: string
  text: string
  editedAt: string | null
}

export type MessageDeletedEvent = {
  messageId: string
  threadId: string
}

export type MessageSupersededEvent = {
  messageId: string
  threadId: string
  kind: SupersedeKind
  replacementTurnId?: string | null
}

export type ThreadBranchedResponse = {
  threadId: string
  title: string
  branchedFromThreadId: string
  branchedFromMessageId: string
}

export type RegenerateTurnResponse = {
  outcome: 'InPlace' | 'Branched'
  threadId: string
  turnId: string
  supersededMessageId?: string | null
  branchTitle?: string | null
  branchedFromThreadId?: string | null
  branchedFromMessageId?: string | null
}

export type EditAndResendResponse = {
  outcome: 'InPlace' | 'Branched'
  threadId: string
  messageId: string
  text: string
  editedAt: string
  queuedTurns: number
  supersededMessageIds?: string[] | null
  branchTitle?: string | null
  branchedFromThreadId?: string | null
  branchedFromMessageId?: string | null
}

export type ThreadSearchHit = {
  threadId: string
  roomId: string
  roomName: string
  roomKind: RoomKind
  title: string
  lastActivityAt: string
}

export type MessageSearchHit = {
  messageId: string
  threadId: string
  roomId: string
  roomName: string
  roomKind: RoomKind
  threadTitle: string
  authorKind: AuthorKind
  authorId: string
  authorName: string
  snippet: string
  at: string
}

export type ChatSearchResponse = {
  threads: ThreadSearchHit[]
  messages: MessageSearchHit[]
}

export type GifItem = {
  id: string
  title: string
  url: string
  previewUrl: string
  width: number
  height: number
  previewWidth: number
  previewHeight: number
}

export type GifPage = {
  items: GifItem[]
  page: number
  hasNext: boolean
}

export type GifStatus = {
  enabled: boolean
}

export type ChatFolder = { id: string; name: string }

export type Room = {
  id: string
  kind: RoomKind
  name: string
  agents: string[]
  people: string[]
  owner: string | null
  canManage: boolean
  archivedAt: string | null
  archivedBy: string | null
  openToOrg?: boolean
  groupId?: string | null
  openToGroup?: boolean
  unreadCount?: number
  notificationLevel?: NotificationLevel
  mutedUntil?: string | null
  mainThreadId?: string | null
  lastActivityAt?: string | null
  allowMemberYolo?: boolean
  pinnedAt?: string | null
  folderId?: string | null
  folderName?: string | null
  chatRetentionDays?: number | null
}
/** An agent listening in a thread until `expiresAt` (unless it's named again or posts). */
export type Listening = { agent: string; expiresAt: string }
/** Warm prompt-cache entry for one agent in a thread. */
export type PromptCacheEntry = {
  agent: string
  tier: 'interactive' | 'background' | string
  ttlSeconds: number
  warmUntil: string
  expiresInSeconds: number
  provider: string
  model: string
  lastCacheCreationTokens?: number | null
  lastCacheReadTokens?: number | null
  clientDeadlineMs?: number
}

/** SignalR payload when a thread's prompt-cache state changes or clears. */
export type PromptCacheChangedEvent = {
  threadId: string
  cleared: boolean
  entry?: PromptCacheEntry | null
}

/** A person's active chat yolo mode in a thread. */
export type ActiveYolo = { personId: string; until: string }
export type Thread = {
  id: string
  title: string
  startedAt: string
  listening: Listening[]
  canDelete: boolean
  offRecord?: boolean
  yolo?: ActiveYolo[]
  lastMessageAt?: string | null
  hasUnread?: boolean
  notificationLevel?: NotificationLevel
  mutedUntil?: string | null
  isMain?: boolean
  promptCache?: PromptCacheEntry[] | null
  continuedFromThreadId?: string | null
  continuedFromTitle?: string | null
  continuedToThreadId?: string | null
  continuedToTitle?: string | null
  compactionCount?: number
  branchedFromThreadId?: string | null
  branchedFromTitle?: string | null
  branchedFromMessageId?: string | null
  branches?: ThreadBranchLink[] | null
  pinnedAt?: string | null
}
/** What deleting a chat or a room would lose, as the delete dialog says it; the workspace's counts are null unless it is `known` or `tooLarge`. */
export type Loss = { chats: number; sharedFiles: number; sharedBytes: number; workspace: 'known' | 'tooLarge' | 'unknown' | 'hidden'; workspaceFiles: number | null; workspaceBytes: number | null; backupDays: number; offBoxCopy: boolean }
/** One line of a room's notices, ids read as names: a person no longer in the org reads "Someone". */
export type RoomNotice = { at: string; kind: 'Created' | 'OwnerChanged' | 'Archived' | 'Restored' | 'AdminJoined' | 'Renamed' | 'PeopleChanged' | 'AgentsChanged' | 'Deleted' | 'MachineReset' | 'RetentionChanged'; actorName: string; subjectName: string | null; retentionDays?: number | null }
export type ListeningChangedEvent = { threadId: string; listening: Listening[] }
/** A shared room changed (renamed, its people or agents, its owner handed on, or archived or restored): the ids alone. */
export type RoomChangedEvent = { roomId: string; threadId: string | null }
/** A shared room was deleted for everyone in it. */
export type RoomDeletedEvent = { roomId: string; threadId: string | null }
/** A chat was deleted for everyone in its room: the room and the chat. */
export type ThreadDeletedEvent = { roomId: string; threadId: string }
/** A chat's state changed (e.g. off the record): the room and the chat. */
export type ThreadChangedEvent = { roomId: string; threadId: string }
export type PersonSummary = {
  id: string
  displayName: string
  role: 'Admin' | 'Member'
  disabledAt?: string | null
  erasedAt?: string | null
}
export type ModelRoutingPolicy = {
  enabled: boolean
  escalateOnHighEffort: boolean
  escalateOnDoomLoop: boolean
  escalateOnVerificationFailure: boolean
  escalateOnContextOverflow: boolean
  escalateOnComplexTask: boolean
  useAdvisorBeforeEscalation?: boolean
}
export type AgentRuntimeKind = 'Native' | 'ExternalAcp' | 'ExternalA2a'
export type A2aAuthScheme = 'None' | 'Bearer' | 'ApiKey'
export type A2aSkillSummaryView = {
  id: string
  name: string
  description: string | null
}
export type A2aAgentView = {
  baseUrl: string
  rpcEndpointUrl: string
  agentCardUrl: string
  allowInternalNetwork: boolean
  allowSelfHost: boolean
  authScheme: A2aAuthScheme
  authHeaderName: string | null
  hasAuthToken: boolean
  streamingSupported: boolean
  skills: A2aSkillSummaryView[]
  lastDiscoveredAt: string
}
export type ExternalAgentView = {
  deviceId: string
  deviceName: string
  acpAgentSlug: string
  presetKind: string
  deviceOnline: boolean
  devicePaused: boolean
  defaultWorkspaceRootAlias: string | null
}
export type AgentSummary = { id: string; displayName: string; role?: string; soul?: string; provider?: string; model?: string; tools?: string[]; fallbacks?: { provider: string; model: string }[]; escalationModel?: { provider: string; model: string } | null; hasEscalationModel?: boolean; escalationModelLabel?: string | null; contextWindow?: number | null; commandSeconds?: number | null; containers?: boolean; skillReview?: boolean; learns?: boolean; ttsVoice?: string | null; groupIds?: string[]; knowledgeCollectionIds?: string[]; memoryScope?: 'Conversation' | 'Shared'; excludePrivateChatsFromSharedMemory?: boolean; defaultReasoningEffort?: ReasoningEffort | null; modelRouting?: ModelRoutingPolicy | null; runtime?: AgentRuntimeKind; isPersonalExternal?: boolean; external?: ExternalAgentView | null; a2a?: A2aAgentView | null }

/** `listening`: an untagged turn of an engaged agent, which Send away can stop; absent (an older server) means not. `startedAt`: when the turn began, on the server's clock; absent from an older server. */
export type TurnStartedEvent = { turnId: string; threadId: string; agent: string; listening?: boolean; startedAt?: string }
/**
 * A turn that is running now, as the server reads it back (what a reload or a reconnect asks for): `agent` is the agent's id, not its
 * name; `tool` is the latest open call that is not waiting for approval, by name only, and null for a parked turn.
 */
export type ChecklistItemStatus = 'pending' | 'in_progress' | 'done'
export type ChecklistItem = { id: string; title: string; status: ChecklistItemStatus }
export type TurnChecklistUpdatedEvent = { threadId: string; turnId: string; agent: string; tasks: ChecklistItem[] }
export type SteeringNote = { by: string; byName: string; text: string; at: string }
export type TurnSteeredEvent = { threadId: string; turnId: string; by: string; byName: string; text: string; at: string }
export type RunningTurn = { turnId: string; agent: string; listening: boolean; startedAt: string; step: number; tool: string | null; steering?: SteeringNote[]; checklist?: ChecklistItem[] | null }
export type TurnDeltaEvent = { turnId: string; text: string }
export type TurnCompletedEvent = { turnId: string }
/** `detail` is the provider's own error; the server sends it to admins only. */
export type TurnFailedEvent = { turnId: string; message: string; detail?: string }

/** Who put a file in the thread, and how: the person, or a tool of which agent. */
export type FileProvenance = { class: string; by: string; tool: string | null; label: string }
/** A file part's data: the file itself and how it is drawn, versioned by kind 1. */
export type FilePartData = { artifactId: string; title: string; mediaType: string; size: number; sha256: string; display: 'image' | 'text' | 'download'; source: boolean; provenance: FileProvenance }
/** A live workspace web preview part's data (`kind: 'preview'`, `kindVersion: 1`). */
export type PreviewPartData = { agent: string; port: number; path: string; title: string }
/** A clickable knowledge source citation part's data (`kind: 'knowledge-citation'`, `kindVersion: 1`). */
export type KnowledgeCitationPartData = { collectionId: string; collectionSlug: string; collectionName: string; path: string; title: string; headingPath?: string | null }
export type PreviewConfig = { enabled: boolean; wildcard: boolean }
export type ActivePreview = {
  id: string
  roomId: string
  roomName: string
  threadId: string | null
  threadTitle: string | null
  agent: string | null
  agentName: string | null
  reference: string | null
  ports: number[]
}
export type WorkspacePorts = { ports: number[]; running: boolean }
export type OpenPreviewRequest = { reference?: string; agent?: string; port: number; path?: string }
export type OpenPreviewResponse = { url: string; port: number; path: string }
export type OpenScreenRequest = { agent?: string; viewOnly?: boolean }
export type OpenScreenResponse = { url: string; port: number; viewOnly: boolean; agent: string }
export type PreviewTarget = { reference?: string; agent?: string; port: number; path: string; title: string }
/** A part of a turn as the chat draws it: its place in the thread and its content (see `FilePartData` for kind `file`). */
export type TurnPart = { threadId: string; turnId: string; seq: number; at: string; part: { partId: string; kind: string; kindVersion: number; callId: string | null; summary: string; data: unknown } }

export type Approval = { turnId: string; callId: string; agent: string; tool: string; arguments: string; reason: string; owner: string; ownerName: string; target: 'person' | 'room' | 'org'; canApprove: boolean; canDeny: boolean; requestedAt: string; expiresAt: string; canAllowTurn: boolean; canAlwaysAllow: boolean; standingLabel: string | null; turnLabel: string | null; listening?: boolean; yoloEligible?: boolean }
/** How far an approval reaches: `once` (default), `turn` (this reply's later calls) or `always` (a standing rule). */
export type ApprovalMode = 'once' | 'turn' | 'always'
/** A later turn an undo would take with it: whose it was, which agent made it, and when. */
export type AlsoUndone = { turnId: string; person: string; agent: string; createdAt: string }
/** One path a turn changed: its kind, its size afterwards (null for a folder or a link), and the path. */
export type TurnChange = { path: string; size: number | null; kind: 'Added' | 'Modified' | 'Deleted' }
/** A turn's changes to a workspace as the viewer sees them, newest first. */
/** `changedFiles`: the turn's files were measured and found changed. False: not known, so the card says only that it ran commands. */
/** `changes` and `changeCount`: the measured diff's first five entries and its true count; empty and zero when the viewer may not read the workspace as it is now, or nothing was measured. */
/** `group`: the workspace's stable group (the files panel's history list filters by it); `otherChanges`: later turns an undo takes that the reader can't see. */
export type Checkpoint = { turnId: string; agent: string; createdAt: string; undone: boolean; canUndo: boolean; canRedo: boolean; alsoUndoes: AlsoUndone[]; otherChanges?: number; whyNot: string | null; changedFiles: boolean; changes: TurnChange[]; changeCount: number; group?: string }
/** The thread's checkpoints changed without a turn ending (a turn's files were measured after it had): re-read them. */
export type CheckpointsChangedEvent = { threadId: string }

/** A workspace the thread's turns touched, as the files panel lists it. `ref` is opaque (a turn's id), never a workspace key. */
export type ThreadWorkspace = { ref: string; label: string; agent: string; lastUsedAt: string; group?: string }
/** One entry of a folder listing: `kind` is the sandbox's own ("file", "dir", "link", anything else); `changed` marks the latest measured turn's diff. */
export type WorkspaceFileEntry = { name: string; kind: string; size: number; changed: boolean }
/**
 * One folder of a workspace. `cut`: the sandbox held more than it listed. `changesTruncated`: the latest turn's diff kept fewer
 * paths than it changed, so an unmarked entry is "not among the retained paths", not "unchanged" - the panel warns, never a complete set.
 */
export type WorkspaceFolder = { entries: WorkspaceFileEntry[]; cut: boolean; changesTruncated: boolean }
/** A file's content as the sandbox read it: `text` is empty when `binary` (the size and flag describe it); `cut`: the file holds more than the cap. */
export type WorkspaceFileContent = { text: string; size: number; cut: boolean; binary: boolean }
export type ApprovalRequestedEvent = Approval & { threadId: string }
export type ApprovalResolvedEvent = { threadId: string; turnId: string; callId: string; granted: boolean; reason: string; by: string | null; byName: string | null }
/** Sent to the owner when someone else (an admin) decided their approval. */
export type ApprovalDecidedForYouEvent = { threadId: string; tool: string; granted: boolean; byName: string }
/** `step`: which step of the turn this call belongs to; absent from an older server. */
export type ToolStartedEvent = { threadId: string; turnId: string; callId: string; tool: string; step?: number }
export type ToolFinishedEvent = { threadId: string; turnId: string; callId: string; outcome: 'Succeeded' | 'Failed' | 'Refused' | 'Denied' }
export type TurnResetEvent = { turnId: string }

export type VaultRequestStatus = 'pending' | 'submitted' | 'cancelled'
export type VaultFieldName = 'username' | 'password' | 'token'
export type VaultSubmitPayload = { username?: string; password?: string; token?: string }

export type VaultRequest = {
  id: string
  threadId: string
  turnId: string
  agent: string
  targetPersonId: string
  targetPersonName: string
  serviceName: string
  description: string | null
  allowedOrigins: string[]
  fields: VaultFieldName[]
  secretName: string
  status: VaultRequestStatus
  canSubmit: boolean
  canCancel: boolean
  createdAt: string
  submittedAt: string | null
  cancelledAt: string | null
}

export type McpElicitationStatus = 'pending' | 'accepted' | 'declined' | 'cancelled' | 'timedOut'

export type McpElicitationField = {
  name: string
  type: 'string' | 'number' | 'integer' | 'boolean'
  title: string | null
  description: string | null
  required: boolean
  minLength: number | null
  maxLength: number | null
  format: 'email' | 'uri' | 'date' | 'date-time' | null
  enumValues: string[] | null
  enumNames: string[] | null
  minimum: number | null
  maximum: number | null
  defaultValue: string | number | boolean | null
}

export type McpElicitation = {
  id: string
  threadId: string
  turnId: string
  callId: string
  agent: string
  serverSlug: string
  serverName: string
  toolName: string
  message: string
  fields: McpElicitationField[]
  status: McpElicitationStatus
  targetPersonId: string
  targetPersonName: string
  canAccept: boolean
  canDecline: boolean
  createdAt: string
  expiresAt: string
  resolvedAt: string | null
}

export type McpElicitationRespondPayload = {
  action: 'accept' | 'decline' | 'cancel'
  content?: Record<string, string | number | boolean>
}

export type AdminConfigTarget = 'provider' | 'search' | 'voice' | 'image_gen' | 'channel' | 'mcp_server'
export type AdminConfigRequestStatus = 'pending' | 'submitted' | 'cancelled'

export type AdminConfigRequest = {
  id: string
  threadId: string
  turnId: string
  agent: string
  targetPersonId: string
  target: AdminConfigTarget
  title: string
  description: string | null
  presetId: string | null
  providerName: string | null
  providerKind: string | null
  endpointUrl: string | null
  endpointHost: string | null
  isPinnedPreset: boolean
  allowKeyless: boolean
  suggestedModel: string | null
  switchAgentId: string | null
  voiceCapability: string | null
  voiceId: string | null
  channelId: string | null
  channelAgentId: string | null
  mcpSlug: string | null
  mcpName: string | null
  mcpTransport: string | null
  mcpAuthKind: string | null
  mcpAuthHeaderName: string | null
  mcpTrust: string | null
  mcpCommand: string | null
  mcpArgs: string[]
  mcpPlainEnv: Record<string, string>
  mcpSecretEnvKeys: string[]
  mcpAutoEnableTools: boolean
  status: AdminConfigRequestStatus
  outcomeSummary: string | null
  canSubmit: boolean
  canCancel: boolean
  createdAt: string
  submittedAt: string | null
  cancelledAt: string | null
}

export type AdminConfigSubmitPayload = {
  endpointUrl?: string | null
  apiKey?: string | null
  clearKey?: boolean
  testConnection?: boolean
  model?: string | null
  switchAgent?: boolean
  voiceId?: string | null
  botToken?: string | null
  appToken?: string | null
  secret?: string | null
  secretEnvValues?: Record<string, string | null>
  autoEnableTools?: boolean
}

export type MailCalConfigTarget = 'imap_smtp' | 'caldav' | 'fastmail'
export type MailCalConfigRequestStatus = 'pending' | 'submitted' | 'cancelled'
export type MailCalAccessMode = 'full' | 'draft_only' | 'read_only'

export type MailCalConfigRequest = {
  id: string
  threadId: string
  turnId: string
  agent: string
  targetPersonId: string
  target: MailCalConfigTarget
  title: string
  description: string | null
  presetId: string
  isPinnedPreset: boolean
  defaultLabel: string
  suggestedAddress: string | null
  imapEndpoint: string | null
  imapUseTls: boolean
  smtpEndpoint: string | null
  smtpUseTls: boolean
  calDavUrl: string | null
  endpointHost: string | null
  offerCalDav: boolean
  defaultAccessMode: MailCalAccessMode
  status: MailCalConfigRequestStatus
  outcomeSummary: string | null
  canSubmit: boolean
  canCancel: boolean
  createdAt: string
  submittedAt: string | null
  cancelledAt: string | null
}

export type MailCalConfigSubmitPayload = {
  label?: string | null
  accountAddress: string
  username?: string | null
  password: string
  imapEndpoint?: string | null
  imapUseTls?: boolean
  smtpEndpoint?: string | null
  smtpUseTls?: boolean
  calDavUrl?: string | null
  connectCalDav?: boolean
  mailAccessMode?: MailCalAccessMode
  allowInSharedRoomsWithApproval?: boolean
}

export type EgressApprovalStatus = 'pending' | 'approved_once' | 'approved_workspace' | 'denied'
export type EgressApprovalDecision = 'once' | 'workspace' | 'deny'
export type EgressApprovalRequest = {
  id: string
  threadId: string
  workspaceKey: string
  agent: string
  hosts: string[]
  status: EgressApprovalStatus
  canDecide: boolean
  createdAt: string
  decidedAt?: string | null
}

export type TimelineItem =
  | { kind: 'message'; key: string; message: ChatMessage }
  | { kind: 'approval'; key: string; approval: Approval }
  | { kind: 'vault'; key: string; vaultRequest: VaultRequest }
  | { kind: 'adminConfig'; key: string; adminConfigRequest: AdminConfigRequest }
  | { kind: 'mailCalConfig'; key: string; mailCalConfigRequest: MailCalConfigRequest }
  | { kind: 'egressApproval'; key: string; egressApproval: EgressApprovalRequest }
  | { kind: 'mcpElicitation'; key: string; elicitation: McpElicitation }
  | { kind: 'typing'; key: string; turnId: string; agent: string; agentName: string; listening?: boolean; text: string; narration: string[]; steering?: SteeringNote[]; tool?: string; startedAt: number; step?: number; waiting?: 'you' | 'someone' | 'queued'; neutral?: boolean }
  | { kind: 'failed'; key: string; turnId: string; message: string; detail?: string }
  | { kind: 'files'; key: string; turnId: string; parts: TurnPart[] }

export type ShareTargetRoom = { id: string; name: string; openToOrg: boolean }
export type ShareExcerptPreview = {
  suggestedTitle: string
  excerpt: string
  messageCount: number
  truncated: boolean
  targetRooms: ShareTargetRoom[]
}
export type ShareExcerptResult = { roomId: string; threadId: string; messageId: string }

export type SubagentStatus = 'Queued' | 'Running' | 'WaitingOnChild' | 'Completed' | 'Failed' | 'Cancelled' | 'Paused'
export type SubagentCallSummary = {
  callId: string
  tool: string
  outcome: 'Succeeded' | 'Failed' | 'Refused' | 'Denied'
  withheld: boolean
  spawnedChildRunId: string | null
}
export type SubagentStepSummary = {
  step: number
  at: string
  calls: SubagentCallSummary[]
}
export type SubagentGitStatus = {
  branch: string
  baseBranch: string
  worktreePath: string
  commitsAhead: number
  dirtyFiles: number
  prUrl?: string | null
  prNumber?: number | null
  updatedAt: string
}
export type SubagentRunActivity = {
  id: string
  parentTurnId: string
  parentSubagentRunId: string | null
  parentAgentId: string
  parentAgentName: string
  targetAgentId: string
  targetAgentName: string
  status: SubagentStatus
  depth: number
  maxDepth: number
  step: number
  maxSteps: number
  taskSummary: string
  allowedTools: string[]
  resultSummary: string | null
  failureReason: string | null
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  canResume?: boolean
  resumeCount?: number
  hasPendingCheckpoint?: boolean
  lastCheckpointAt?: string | null
  nextRetryAt?: string | null
  retryReason?: string | null
  steps: SubagentStepSummary[]
  git?: SubagentGitStatus | null
}

export type BackgroundProcessStatus = 'watching' | 'completed' | 'cancelled'
export type BackgroundProcessActivity = {
  processId: string
  name: string | null
  commandSummary: string
  agentId: string
  agentName: string
  status: BackgroundProcessStatus
  exitCode: number | null
  pollCount: number
  startedAt: string
  completedAt: string | null
}

export type ThreadActivity = {
  threadId: string
  subagentRuns: SubagentRunActivity[]
  processes: BackgroundProcessActivity[]
}

export type ThreadActivityChangedEvent = { threadId: string }
export type BoardChangedEvent = { boardId: string; cardId?: string | null; kind: string }
export type {
  BrowserProfileScopeKind,
  BrowserProfileView,
  BrowserRecordingStateView,
  CompiledBrowserSkillDraft,
  ThreadBrowserSessionStatusView,
} from '@/features/settings/browserProfilesApi'

export type MessageAlertEvent = {
  roomId: string
  threadId: string
  messageId: string
  roomKind: RoomKind
  isMainThread: boolean
  authorKind: AuthorKind
  authorId: string
  authorName: string
  title: string
  preview: string
  at: string
  notify: boolean
}

export type WorkspaceTargetKind = 'managed_sandbox' | 'node_clone' | 'node_worktree' | 'node_direct' | 'ssh_host'
export type GitCheckpointMode = 'off' | 'git_stash'
export type NodeWorkspacePosture = 'Scrubbed' | 'DevToolchain' | 'Unconfined'

export type AdvertisedWorkspaceRootView = {
  alias: string
  isGitRepo: boolean
  displayLeaf: string
}

export type EligibleWorkspaceDeviceView = {
  id: string
  name: string
  online: boolean
  paused: boolean
  workspacePosture: NodeWorkspacePosture
  allowGitWorktrees: boolean
  allowGitClones?: boolean
  cloneOnly?: boolean
  roots: AdvertisedWorkspaceRootView[]
}

export type EligibleSshTargetView = {
  id: string
  name: string
  host: string
  port: number
  username: string
  rootPath: string
  verified: boolean
}

export type RoomWorkspaceBindingView = {
  workspaceKey: string
  targetKind: WorkspaceTargetKind
  deviceId: string | null
  deviceName: string | null
  deviceOnline: boolean
  devicePaused: boolean
  devicePosture: NodeWorkspacePosture | null
  rootAlias: string | null
  displayLeaf: string | null
  worktreeBranch: string | null
  cloneBranch?: string | null
  cloneFetchCommand?: string | null
  gitCheckpointMode: GitCheckpointMode
  allowPersonalDevices: boolean
  allowDirectNodeWorkspaces: boolean
  isSharedRoom?: boolean
  canManageBinding?: boolean
  allowWorkspaceHosts?: boolean
  eligibleDevices: EligibleWorkspaceDeviceView[]
  sshTargetId?: string | null
  sshTargetName?: string | null
  sshDisplayHost?: string | null
  allowSshWorkspaces?: boolean
  allowPersonalSshWorkspaces?: boolean
  eligibleSshTargets?: EligibleSshTargetView[]
}

export type PutRoomWorkspaceBindingInput = {
  targetKind: WorkspaceTargetKind
  deviceId?: string | null
  rootAlias?: string | null
  worktreeBranch?: string | null
  gitCheckpointMode?: GitCheckpointMode
  sshTargetId?: string | null
}
