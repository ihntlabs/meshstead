import { ApiError, api } from '@/shared/api/client'
import type { ActivePreview, AdminConfigRequest, AdminConfigSubmitPayload, AgentSummary, Approval, ApprovalMode, BrowserProfileView, BrowserRecordingStateView, ChatFolder, ChatMessage, ChatSearchResponse, Checkpoint, CompiledBrowserSkillDraft, EditAndResendResponse, EgressApprovalDecision, EgressApprovalRequest, GifPage, GifStatus, Loss, MailCalConfigRequest, MailCalConfigSubmitPayload, McpElicitation, McpElicitationRespondPayload, MessageReactionsChangedEvent, NotificationLevel, OpenPreviewRequest, OpenPreviewResponse, OpenScreenRequest, OpenScreenResponse, PersonSummary, PreviewConfig, PutRoomWorkspaceBindingInput, ReasoningEffort, RegenerateTurnResponse, Room, RoomNotice, RoomWorkspaceBindingView, RunningTurn, ShareExcerptPreview, ShareExcerptResult, Thread, ThreadActivity, ThreadBranchedResponse, ThreadBrowserSessionStatusView, ThreadWorkspace, TurnPart, UploadedAttachment, VaultRequest, VaultSubmitPayload, WorkspaceFileContent, WorkspaceFolder, WorkspacePorts } from './types'

export const listRooms = () => api<Room[]>('/api/rooms')
export const listPeople = () => api<PersonSummary[]>('/api/people')
export const listAgents = () => api<AgentSummary[]>('/api/agents')
export const openPrivateRoom = (agentId: string) => api<{ roomId: string }>(`/api/agents/${encodeURIComponent(agentId)}/private-room`, { method: 'POST' })
export const openDirectRoom = (personId: string) => api<{ roomId: string }>(`/api/people/${encodeURIComponent(personId)}/direct-room`, { method: 'POST' })
export const listThreads = (roomId: string) => api<Thread[]>(`/api/rooms/${roomId}/threads`)
export const openMainThread = (roomId: string) => api<{ threadId: string }>(`/api/rooms/${roomId}/main-thread`, { method: 'POST' })
export const startThread = (roomId: string, title: string) => api<{ threadId: string }>(`/api/rooms/${roomId}/threads`, { method: 'POST', body: { title } })
export const continueThread = (threadId: string, title?: string) =>
  api<{ threadId: string; title: string; continuedFromThreadId: string; carriedSummary: boolean }>(
    `/api/threads/${encodeURIComponent(threadId)}/continue`,
    { method: 'POST', body: title ? { title } : {} },
  )
export const renameThread = (threadId: string, title: string) =>
  api(`/api/threads/${threadId}/title`, { method: 'PUT', body: { title } })
export const readMessages = (threadId: string, last = 100, beforeVersion?: number | null) =>
  api<ChatMessage[]>(
    `/api/threads/${threadId}/messages?last=${last}${beforeVersion != null ? `&beforeVersion=${beforeVersion}` : ''}`,
  )
export const searchChat = (q: string, opts?: { roomId?: string | null; threadId?: string | null; limit?: number }) => {
  const params = new URLSearchParams({ q })
  if (opts?.roomId) params.set('roomId', opts.roomId)
  if (opts?.threadId) params.set('threadId', opts.threadId)
  if (opts?.limit != null) params.set('limit', String(opts.limit))
  return api<ChatSearchResponse>(`/api/chat/search?${params.toString()}`)
}
export const markThreadRead = (threadId: string, body: { lastReadAt?: string | null; lastReadMessageId?: string | null } = {}) =>
  api(`/api/threads/${encodeURIComponent(threadId)}/read`, { method: 'PUT', body })
export const setThreadMute = (threadId: string, body: { level: NotificationLevel; durationMinutes?: number | null }) =>
  api(`/api/threads/${encodeURIComponent(threadId)}/mute`, { method: 'PUT', body })
export const setRoomMute = (roomId: string, body: { level: NotificationLevel; durationMinutes?: number | null }) =>
  api(`/api/rooms/${encodeURIComponent(roomId)}/mute`, { method: 'PUT', body })
export const setRecording = (threadId: string, offRecord: boolean) =>
  api(`/api/threads/${threadId}/record`, { method: 'POST', body: { offRecord } })
export const setThreadYolo = (threadId: string, yolo: boolean, durationMinutes?: number) =>
  api<{ active: boolean; until: string | null }>(`/api/threads/${threadId}/yolo`, {
    method: 'PUT',
    body: durationMinutes != null ? { yolo, durationMinutes } : { yolo },
  })
export const stopTurn = (threadId: string, turnId: string) =>
  api(`/api/threads/${threadId}/turns/${turnId}/stop`, { method: 'POST' })
export const retryTurn = (threadId: string, turnId: string) =>
  api<{ turnId: string }>(`/api/threads/${encodeURIComponent(threadId)}/turns/${encodeURIComponent(turnId)}/retry`, {
    method: 'POST',
  })
export const escalateTurn = (threadId: string, turnId: string) =>
  api<{ turnId: string }>(`/api/threads/${encodeURIComponent(threadId)}/turns/${encodeURIComponent(turnId)}/escalate`, {
    method: 'POST',
  })
export const steerTurn = (threadId: string, turnId: string, text: string) =>
  api<{ turnId: string; by: string; byName: string; text: string; at: string }>(`/api/threads/${threadId}/turns/${turnId}/steer`, {
    method: 'POST',
    body: { text },
  })
export const sendAway = (threadId: string, agentId: string) =>
  api(`/api/threads/${threadId}/agents/${encodeURIComponent(agentId)}/send-away`, { method: 'POST' })
export const postMessage = (
  threadId: string,
  text: string,
  attachmentIds?: string[],
  reasoningEffort?: ReasoningEffort | null,
) =>
  api<{ messageId: string }>(`/api/threads/${threadId}/messages`, {
    method: 'POST',
    body: {
      text,
      ...(attachmentIds?.length ? { attachmentIds } : {}),
      ...(reasoningEffort ? { reasoningEffort } : {}),
    },
  })
export const attachmentUrl = (threadId: string, attachmentId: string) =>
  `/api/threads/${threadId}/attachments/${encodeURIComponent(attachmentId)}`
export async function uploadAttachment(threadId: string, file: File): Promise<UploadedAttachment> {
  const form = new FormData()
  form.append('file', file, file.name)
  const response = await fetch(`/api/threads/${threadId}/attachments`, {
    method: 'POST',
    credentials: 'include',
    body: form,
  })
  if (!response.ok) {
    let message = response.statusText || `Request failed (${response.status})`
    let title: string | undefined
    try {
      const problem = (await response.json()) as { title?: string; detail?: string }
      title = problem.title
      message = problem.detail || problem.title || message
    } catch {
      // non-JSON response
    }
    throw new ApiError(response.status, message, title)
  }
  return (await response.json()) as UploadedAttachment
}
export const deleteAttachment = (threadId: string, attachmentId: string) =>
  api(`/api/threads/${threadId}/attachments/${encodeURIComponent(attachmentId)}`, { method: 'DELETE' })
export const listFiles = (threadId: string) => api<TurnPart[]>(`/api/threads/${threadId}/files`)
export const listThreadPreviews = (threadId: string) => api<TurnPart[]>(`/api/threads/${threadId}/previews`)
export const listThreadCitations = (threadId: string) => api<TurnPart[]>(`/api/threads/${threadId}/citations`)
export const artifactUrl = (threadId: string, artifactId: string) => `/api/threads/${threadId}/artifacts/${artifactId}`
export const getPreviewConfig = () => api<PreviewConfig>('/api/preview/config')
export const openPreview = (threadId: string, body: OpenPreviewRequest) =>
  api<OpenPreviewResponse>(`/api/threads/${threadId}/preview`, { method: 'POST', body })
export const openScreen = (threadId: string, body: OpenScreenRequest) =>
  api<OpenScreenResponse>(`/api/threads/${threadId}/screen`, { method: 'POST', body })
export const stopScreen = (threadId: string, agent?: string) =>
  api<{ stopped: boolean; agent: string }>(
    `/api/threads/${threadId}/screen${agent ? `?agent=${encodeURIComponent(agent)}` : ''}`,
    { method: 'DELETE' },
  )
export const getThreadBrowserSession = (threadId: string, agent: string) =>
  api<ThreadBrowserSessionStatusView>(
    `/api/threads/${encodeURIComponent(threadId)}/browser-session?agent=${encodeURIComponent(agent)}`,
  )
export const saveThreadBrowserProfile = (threadId: string, agent: string) =>
  api<BrowserProfileView>(
    `/api/threads/${encodeURIComponent(threadId)}/browser-session/save`,
    { method: 'POST', body: { agent } },
  )
export const startScreenRecording = (threadId: string, agent: string) =>
  api<BrowserRecordingStateView>(
    `/api/threads/${encodeURIComponent(threadId)}/screen/recording/start`,
    { method: 'POST', body: { agent } },
  )
export const stopScreenRecording = (threadId: string, agent: string, suggestedName?: string) =>
  api<CompiledBrowserSkillDraft>(
    `/api/threads/${encodeURIComponent(threadId)}/screen/recording/stop`,
    { method: 'POST', body: suggestedName ? { agent, suggestedName } : { agent } },
  )
export const listWorkspacePorts = (threadId: string, reference: string) =>
  api<WorkspacePorts>(`/api/threads/${threadId}/workspaces/${encodeURIComponent(reference)}/ports`)
export const listRunningTurns = (threadId: string) => api<RunningTurn[]>(`/api/threads/${threadId}/turns/running`)
export const listApprovals = (threadId: string) => api<Approval[]>(`/api/threads/${threadId}/approvals`)
export const grantApproval = (threadId: string, turnId: string, callId: string, mode: ApprovalMode = 'once') =>
  api(`/api/threads/${threadId}/approvals/${turnId}/${encodeURIComponent(callId)}/grant${mode === 'once' ? '' : `?mode=${mode}`}`, { method: 'POST' })
export const listCheckpoints = (threadId: string, group?: string) =>
  api<Checkpoint[]>(`/api/threads/${threadId}/checkpoints${group ? `?group=${encodeURIComponent(group)}` : ''}`)
export const listThreadWorkspaces = (threadId: string) => api<ThreadWorkspace[]>(`/api/threads/${threadId}/workspaces`)
export const listWorkspaceFiles = (threadId: string, reference: string, path = '.') =>
  api<WorkspaceFolder>(`/api/threads/${threadId}/workspaces/${encodeURIComponent(reference)}/files?path=${encodeURIComponent(path)}`)
export const readWorkspaceFile = (threadId: string, reference: string, path: string) =>
  api<WorkspaceFileContent>(`/api/threads/${threadId}/workspaces/${encodeURIComponent(reference)}/file?path=${encodeURIComponent(path)}`)
export const undoCheckpoint = (threadId: string, turnId: string) =>
  api(`/api/threads/${threadId}/checkpoints/${turnId}/undo`, { method: 'POST' })
export const redoCheckpoint = (threadId: string, turnId: string) =>
  api(`/api/threads/${threadId}/checkpoints/${turnId}/redo`, { method: 'POST' })
export const denyApproval = (threadId: string, turnId: string, callId: string) =>
  api(`/api/threads/${threadId}/approvals/${turnId}/${encodeURIComponent(callId)}/deny`, { method: 'POST' })
export const deleteThread = (threadId: string, clearWorkspace = false) =>
  api<{ threadId: string; requestedAt: string; completedAt: string | null }>(`/api/threads/${threadId}${clearWorkspace ? '?clearWorkspace=true' : ''}`, { method: 'DELETE' })
export const hideThread = (threadId: string) => api(`/api/threads/${threadId}/hidden`, { method: 'PUT' })
export const unhideThread = (threadId: string) => api(`/api/threads/${threadId}/hidden`, { method: 'DELETE' })
export const listHiddenThreads = (roomId: string) => api<Thread[]>(`/api/rooms/${roomId}/threads?hidden=true`)
export const threadLoss = (threadId: string, workspace = false) =>
  api<Loss>(`/api/threads/${threadId}/loss${workspace ? '?workspace=true' : ''}`)
export const roomLoss = (roomId: string) => api<Loss>(`/api/rooms/${roomId}/loss`)
export const threadDownloadUrl = (threadId: string, workspace = false) =>
  `/api/threads/${threadId}/download${workspace ? '?workspace=true' : ''}`
export const roomDownloadUrl = (roomId: string, workspace = true) =>
  `/api/rooms/${roomId}/download${workspace ? '' : '?workspace=false'}`
export const createRoom = (
  name: string,
  people: string[],
  agents: string[],
  openToOrg = false,
  groupId: string | null = null,
  openToGroup = false,
) =>
  api<{ roomId: string }>('/api/rooms', {
    method: 'POST',
    body: {
      name,
      people,
      agents,
      ...(openToOrg ? { openToOrg: true } : {}),
      ...(groupId ? { groupId, openToGroup } : {}),
    },
  })
export const renameRoom = (roomId: string, name: string) =>
  api(`/api/rooms/${roomId}/name`, { method: 'PUT', body: { name } })
export const setRoomPeople = (roomId: string, people: string[]) =>
  api(`/api/rooms/${roomId}/people`, { method: 'PUT', body: people })
export const setRoomOpenToOrg = (roomId: string, openToOrg: boolean) =>
  api(`/api/rooms/${roomId}/open-to-org`, { method: 'PUT', body: { openToOrg } })
export const setRoomAllowMemberYolo = (roomId: string, allowMemberYolo: boolean) =>
  api(`/api/rooms/${roomId}/allow-member-yolo`, { method: 'PUT', body: { allowMemberYolo } })
export const setRoomRetention = (roomId: string, days: number) =>
  api<void>(`/api/rooms/${encodeURIComponent(roomId)}/retention`, { method: 'PUT', body: { days } })
export const setRoomAgents = (roomId: string, agents: string[]) =>
  api(`/api/rooms/${roomId}/agents`, { method: 'PUT', body: agents })
export const transferRoom = (roomId: string, personId: string) =>
  api(`/api/rooms/${roomId}/owner`, { method: 'PUT', body: { personId } })
export const leaveRoom = (roomId: string) => api(`/api/rooms/${roomId}/leave`, { method: 'POST' })
export const archiveRoom = (roomId: string) => api(`/api/rooms/${roomId}/archive`, { method: 'POST' })
export const resetRoomMachine = (roomId: string) => api(`/api/rooms/${roomId}/machine/reset`, { method: 'POST' })
export const restoreRoom = (roomId: string) => api(`/api/rooms/${roomId}/restore`, { method: 'POST' })
export const deleteRoom = (roomId: string) =>
  api<{ roomId: string; requestedAt: string; completedAt: string | null }>(`/api/rooms/${roomId}`, { method: 'DELETE' })
export const listRoomNotices = (roomId: string) => api<RoomNotice[]>(`/api/rooms/${roomId}/notices`)

/** One thing remembered in a chat, for its line under the conversation. */
export type RememberedItem = { kind: 'note' | 'learned'; id: string; agent: string; text: string; at: string }
/** What was remembered in this chat that the signed-in person may read, oldest first. */
export const listRemembered = (threadId: string) => api<RememberedItem[]>(`/api/threads/${threadId}/remembered`)

export const previewShareExcerpt = (threadId: string, messageIds?: string[]) =>
  api<ShareExcerptPreview>(`/api/threads/${threadId}/share/preview`, {
    method: 'POST',
    body: messageIds?.length ? { messageIds } : {},
  })

export const shareExcerpt = (
  threadId: string,
  body: { targetRoomId: string; targetThreadId?: string | null; title?: string; excerpt?: string },
) => api<ShareExcerptResult>(`/api/threads/${threadId}/share`, { method: 'POST', body })

export const getThreadActivity = (threadId: string) => api<ThreadActivity>(`/api/threads/${threadId}/activity`)

export const resumeSubagent = (threadId: string, runId: string, additionalSteps = 0) =>
  api<{ runId: string }>(
    `/api/threads/${encodeURIComponent(threadId)}/subagents/${encodeURIComponent(runId)}/resume${additionalSteps > 0 ? `?additionalSteps=${additionalSteps}` : ''}`,
    { method: 'POST' },
  )

export const listVaultRequests = (threadId: string) =>
  api<VaultRequest[]>(`/api/threads/${threadId}/vault-requests`)
export const submitVaultRequest = (id: string, body: VaultSubmitPayload) =>
  api<VaultRequest>(`/api/vault-requests/${encodeURIComponent(id)}/submit`, { method: 'POST', body })
export const cancelVaultRequest = (id: string) =>
  api<VaultRequest>(`/api/vault-requests/${encodeURIComponent(id)}/cancel`, { method: 'POST' })

export const listAdminConfigRequests = (threadId: string) =>
  api<AdminConfigRequest[]>(`/api/threads/${encodeURIComponent(threadId)}/config-requests`)
export const submitAdminConfigRequest = (id: string, body: AdminConfigSubmitPayload) =>
  api<void>(`/api/admin/config-requests/${encodeURIComponent(id)}/submit`, { method: 'POST', body })
export const cancelAdminConfigRequest = (id: string) =>
  api<void>(`/api/admin/config-requests/${encodeURIComponent(id)}/cancel`, { method: 'POST' })

export const listMailCalConfigRequests = (threadId: string) =>
  api<MailCalConfigRequest[]>(`/api/threads/${encodeURIComponent(threadId)}/mail-cal-config-requests`)
export const submitMailCalConfigRequest = (threadId: string, requestId: string, body: MailCalConfigSubmitPayload) =>
  api<void>(
    `/api/threads/${encodeURIComponent(threadId)}/mail-cal-config-requests/${encodeURIComponent(requestId)}/submit`,
    { method: 'POST', body },
  )
export const cancelMailCalConfigRequest = (threadId: string, requestId: string) =>
  api<void>(
    `/api/threads/${encodeURIComponent(threadId)}/mail-cal-config-requests/${encodeURIComponent(requestId)}/cancel`,
    { method: 'POST' },
  )

export const listMcpElicitations = (threadId: string) =>
  api<McpElicitation[]>(`/api/threads/${encodeURIComponent(threadId)}/mcp-elicitations`)
export const respondMcpElicitation = (id: string, body: McpElicitationRespondPayload) =>
  api<McpElicitation>(`/api/mcp-elicitations/${encodeURIComponent(id)}/respond`, { method: 'POST', body })

export const listEgressApprovals = (threadId: string) =>
  api<EgressApprovalRequest[]>(`/api/threads/${encodeURIComponent(threadId)}/egress-approvals`)
export const decideEgressApproval = (id: string, decision: EgressApprovalDecision) =>
  api<EgressApprovalRequest>(`/api/egress-approvals/${encodeURIComponent(id)}/decide`, {
    method: 'POST',
    body: { decision },
  })

export const editMessage = (threadId: string, messageId: string, text: string) =>
  api<{ messageId: string; text: string; editedAt: string | null }>(`/api/threads/${encodeURIComponent(threadId)}/messages/${encodeURIComponent(messageId)}`, {
    method: 'PUT',
    body: { text },
  })

export const deleteMessage = (threadId: string, messageId: string) =>
  api(`/api/threads/${encodeURIComponent(threadId)}/messages/${encodeURIComponent(messageId)}`, {
    method: 'DELETE',
  })

export const branchThread = (threadId: string, messageId: string, title?: string) =>
  api<ThreadBranchedResponse>(`/api/threads/${encodeURIComponent(threadId)}/branch`, {
    method: 'POST',
    body: title ? { messageId, title } : { messageId },
  })

export const regenerateTurn = (threadId: string, turnId: string) =>
  api<RegenerateTurnResponse>(
    `/api/threads/${encodeURIComponent(threadId)}/turns/${encodeURIComponent(turnId)}/regenerate`,
    { method: 'POST' },
  )

export const editAndResendMessage = (threadId: string, messageId: string, text: string, branchTitle?: string) =>
  api<EditAndResendResponse>(
    `/api/threads/${encodeURIComponent(threadId)}/messages/${encodeURIComponent(messageId)}/resend`,
    { method: 'POST', body: branchTitle ? { text, branchTitle } : { text } },
  )

export const getGifStatus = () => api<GifStatus>('/api/gifs/status')

export const listActivePreviews = () => api<ActivePreview[]>('/api/previews/active')

export const stopPreview = (body: { roomId: string; threadId?: string | null; reference?: string | null; agent?: string | null }) =>
  api('/api/previews/stop', { method: 'POST', body })

export const stopBackgroundProcess = (threadId: string, processId: string) =>
  api(`/api/threads/${encodeURIComponent(threadId)}/processes/${encodeURIComponent(processId)}/stop`, { method: 'POST' })

export const getTrendingGifs = (page = 1, perPage = 24) =>
  api<GifPage>(`/api/gifs/trending?page=${page}&perPage=${perPage}`)

export const searchGifs = (q: string, page = 1, perPage = 24) =>
  api<GifPage>(`/api/gifs/search?q=${encodeURIComponent(q)}&page=${page}&perPage=${perPage}`)

export const addMessageReaction = (threadId: string, messageId: string, emoji: string) =>
  api<MessageReactionsChangedEvent>(
    `/api/threads/${encodeURIComponent(threadId)}/messages/${encodeURIComponent(messageId)}/reactions`,
    { method: 'PUT', body: { emoji } },
  )

export const removeMessageReaction = (threadId: string, messageId: string, emoji: string) =>
  api<MessageReactionsChangedEvent>(
    `/api/threads/${encodeURIComponent(threadId)}/messages/${encodeURIComponent(messageId)}/reactions?emoji=${encodeURIComponent(emoji)}`,
    { method: 'DELETE' },
  )

export const getRoomWorkspaceBinding = (roomId: string) =>
  api<RoomWorkspaceBindingView>(`/api/rooms/${encodeURIComponent(roomId)}/workspace-binding`)

export const putRoomWorkspaceBinding = (roomId: string, body: PutRoomWorkspaceBindingInput) =>
  api<RoomWorkspaceBindingView>(`/api/rooms/${encodeURIComponent(roomId)}/workspace-binding`, {
    method: 'PUT',
    body,
  })

export const listChatFolders = () => api<ChatFolder[]>('/api/me/chat-folders')
export const createChatFolder = (name: string) =>
  api<ChatFolder & { url?: string }>('/api/me/chat-folders', { method: 'POST', body: { name } })
export const renameChatFolder = (folderId: string, name: string) =>
  api<ChatFolder>(`/api/me/chat-folders/${encodeURIComponent(folderId)}`, { method: 'PUT', body: { name } })
export const deleteChatFolder = (folderId: string) =>
  api(`/api/me/chat-folders/${encodeURIComponent(folderId)}`, { method: 'DELETE' })
export const pinRoom = (roomId: string) =>
  api(`/api/rooms/${encodeURIComponent(roomId)}/pin`, { method: 'PUT' })
export const unpinRoom = (roomId: string) =>
  api(`/api/rooms/${encodeURIComponent(roomId)}/pin`, { method: 'DELETE' })
export const setRoomFolder = (roomId: string, folderId: string) =>
  api(`/api/rooms/${encodeURIComponent(roomId)}/folder`, { method: 'PUT', body: { folderId } })
export const clearRoomFolder = (roomId: string) =>
  api(`/api/rooms/${encodeURIComponent(roomId)}/folder`, { method: 'DELETE' })
export const pinThread = (threadId: string) =>
  api(`/api/threads/${encodeURIComponent(threadId)}/pin`, { method: 'PUT' })
export const unpinThread = (threadId: string) =>
  api(`/api/threads/${encodeURIComponent(threadId)}/pin`, { method: 'DELETE' })
