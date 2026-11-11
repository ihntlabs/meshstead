import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { useChat } from '@/features/chat/store'
import { stubApi } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

const a = {
  turnId: 'u1',
  callId: 'c1',
  agent: 'jules',
  tool: 'list_clear',
  arguments: '{"name":"Shopping"}',
  reason: "list_clear can't be undone.",
  owner: 'p1',
  ownerName: 'Jeff',
  target: 'room' as const,
  canApprove: true,
  canDeny: true,
  requestedAt: '2026-11-10T12:00:00Z',
  expiresAt: '2026-11-11T12:00:00Z',
}

describe('approvals', () => {
  beforeEach(() => setActivePinia(createPinia()))
  afterEach(() => vi.unstubAllGlobals())

  it('an_approval_request_adds_a_card_and_drops_the_typing_bubble', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    const approvals = chat.timeline.filter((i) => i.kind === 'approval')
    expect(approvals).toHaveLength(1)
    expect(approvals[0]).toMatchObject({ approval: { tool: 'list_clear' } })
    expect(chat.timeline.filter((i) => i.kind === 'typing')).toHaveLength(0)
  })

  it('the_same_request_twice_is_one_card', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, threadId: 't1' })
    chat.onApprovalRequested({ ...a, threadId: 't1' })
    expect(chat.timeline.filter((i) => i.kind === 'approval')).toHaveLength(1)
  })

  it('a_request_for_another_thread_is_ignored', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, threadId: 't2' })
    expect(chat.timeline.filter((i) => i.kind === 'approval')).toHaveLength(0)
  })

  it('resolving_removes_the_card', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, threadId: 't1' })
    chat.onApprovalResolved({ threadId: 't1', turnId: 'u1', callId: 'c1', granted: true, reason: 'granted', by: 'p1', byName: 'Jeff' })
    expect(chat.timeline.filter((i) => i.kind === 'approval')).toHaveLength(0)
  })

  it('the_owner_is_told_when_someone_else_decided', () => {
    const chat = useChat()
    chat.onApprovalDecidedForYou({ threadId: 't9', tool: 'list_clear', granted: false, byName: 'Jeff' })
    expect(toast.info).toHaveBeenCalledWith('Jeff declined list_clear for you.')
    chat.onApprovalDecidedForYou({ threadId: 't9', tool: 'list_clear', granted: true, byName: 'Jeff' })
    expect(toast.info).toHaveBeenCalledWith('Jeff approved list_clear for you.')
  })

  it('tool_started_names_the_tool_and_finished_clears_it', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })

    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })
    expect(chat.timeline.find((i) => i.kind === 'typing')).toMatchObject({ tool: 'web_fetch' })

    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c1', outcome: 'Succeeded' })
    expect(chat.timeline.find((i) => i.kind === 'typing')?.tool).toBeUndefined()
  })

  it('turn_reset_empties_the_bubble', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'partial' })
    chat.onTurnReset({ turnId: 'u1' })
    expect(chat.timeline.find((i) => i.kind === 'typing')?.text).toBe('')
  })

  it('approving_calls_the_api_and_removes_the_card', async () => {
    const { calls } = stubApi({ 'POST /api/threads/t1/approvals/u1/c1/grant': { status: 204 } })
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    await chat.approve(a)

    expect(calls).toContain('POST /api/threads/t1/approvals/u1/c1/grant')
    expect(chat.timeline.filter((i) => i.kind === 'approval')).toHaveLength(0)
  })

  it('a_refused_approval_keeps_the_page_alive_and_reloads_the_list', async () => {
    const { calls } = stubApi({
      'POST /api/threads/t1/approvals/u1/c1/grant': { status: 409, body: { title: 'This approval has expired.' } },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
    })
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    await expect(chat.approve(a)).resolves.toBeUndefined()

    expect(calls).toContain('GET /api/threads/t1/approvals')
    expect(chat.timeline.filter((i) => i.kind === 'approval')).toHaveLength(0)
  })

  it('tool_finished_before_started_leaves_no_stuck_tool_line', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })

    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c1', outcome: 'Succeeded' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })

    expect(chat.timeline.find((i) => i.kind === 'typing')?.tool).toBeUndefined()
  })

  it('a_tool_starting_clears_the_streamed_text', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'let me check' })

    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })

    expect(chat.timeline.find((i) => i.kind === 'typing')).toMatchObject({ text: '', tool: 'web_fetch' })
  })
})
