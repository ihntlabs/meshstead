import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { useChat } from '@/features/chat/store'
import { flush, stubApi, stubApiDeferred } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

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
  canAllowTurn: false,
  canAlwaysAllow: false,
  standingLabel: null as string | null,
  turnLabel: null as string | null,
}

describe('approvals', () => {
  beforeEach(() => setActivePinia(createPinia()))
  afterEach(() => vi.unstubAllGlobals())

  it('an_approval_request_adds_a_card_and_keeps_the_typing_bubble_above_it', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    const approvals = chat.timeline.filter((i) => i.kind === 'approval')
    expect(approvals).toHaveLength(1)
    expect(approvals[0]).toMatchObject({ approval: { tool: 'list_clear' } })
    expect(chat.timeline.map((i) => i.kind)).toEqual(['typing', 'approval'])
  })

  it('a_cards_listening_flag_comes_from_the_server_and_is_absent_from_an_older_one', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, callId: 'c1', listening: true, threadId: 't1' })
    chat.onApprovalRequested({ ...a, callId: 'c2', listening: false, threadId: 't1' })
    chat.onApprovalRequested({ ...a, callId: 'c3', threadId: 't1' }) // an older server sends no such field

    expect(chat.approvals.map((x) => [x.callId, x.listening])).toEqual([['c1', true], ['c2', false], ['c3', undefined]])
  })

  it('narration_survives_an_approval_request', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'Found the list.' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c0', tool: 'list_read' })
    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c0', outcome: 'Succeeded' })
    chat.onTurnDelta({ turnId: 'u1', text: 'Clearing it now.' })

    chat.onApprovalRequested({ ...a, threadId: 't1' })

    expect(chat.timeline.find((i) => i.kind === 'typing')).toMatchObject({ narration: ['Found the list.', 'Clearing it now.'], text: '', tool: undefined })
  })

  it('a_waiting_bubble_says_whose_approval_it_waits_for', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onApprovalRequested({ ...a, threadId: 't1' })
    expect(chat.timeline.find((i) => i.kind === 'typing')).toMatchObject({ waiting: 'you' })

    chat.onApprovalResolved({ threadId: 't1', turnId: 'u1', callId: 'c1', granted: true, reason: '', by: 'p1', byName: 'Jeff' })
    chat.onApprovalRequested({ ...a, callId: 'c2', canApprove: false, canDeny: false, threadId: 't1' })
    expect(chat.timeline.find((i) => i.kind === 'typing')).toMatchObject({ waiting: 'someone' })
  })

  it('after_the_approval_a_tool_start_carries_on_in_the_same_bubble', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'Clearing it now.' })
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    chat.onApprovalResolved({ threadId: 't1', turnId: 'u1', callId: 'c1', granted: true, reason: '', by: 'p1', byName: 'Jeff' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'list_clear' })
    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c1', outcome: 'Succeeded' })
    chat.onTurnDelta({ turnId: 'u1', text: 'Done, checking.' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c3', tool: 'list_read' })

    const bubbles = chat.timeline.filter((i) => i.kind === 'typing')
    expect(bubbles).toHaveLength(1)
    expect(bubbles[0]).toMatchObject({ narration: ['Clearing it now.', 'Done, checking.'], tool: 'list_read' })
    expect(bubbles[0]).not.toHaveProperty('waiting', expect.anything())
  })

  it('two_approvals_in_one_turn_keep_one_bubble', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onApprovalRequested({ ...a, threadId: 't1' })
    chat.onApprovalRequested({ ...a, callId: 'c2', threadId: 't1' })
    expect(chat.timeline.map((i) => i.kind)).toEqual(['typing', 'approval', 'approval'])
  })

  it('a_completed_turn_removes_the_waiting_bubble', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onApprovalRequested({ ...a, threadId: 't1' })
    expect(chat.timeline.filter((i) => i.kind === 'typing')).toHaveLength(1)

    chat.onApprovalResolved({ threadId: 't1', turnId: 'u1', callId: 'c1', granted: true, reason: '', by: 'p1', byName: 'Jeff' })
    chat.onTurnCompleted({ turnId: 'u1' })
    expect(chat.timeline.filter((i) => i.kind === 'typing')).toHaveLength(0)
  })

  it('a_denial_that_ends_the_turn_removes_the_bubble', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'Clearing it now.' })
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    // What the server sends for a denial: the card resolves, the call finishes as Denied; the turn then winds up.
    chat.onApprovalResolved({ threadId: 't1', turnId: 'u1', callId: 'c1', granted: false, reason: 'Declined.', by: 'p1', byName: 'Jeff' })
    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c1', outcome: 'Denied' })
    expect(chat.timeline.filter((i) => i.kind === 'typing')).toHaveLength(1) // the agent is still answering

    chat.onTurnCompleted({ turnId: 'u1' })
    expect(chat.timeline.filter((i) => i.kind === 'typing')).toHaveLength(0)
    expect(chat.timeline.filter((i) => i.kind === 'approval')).toHaveLength(0)
  })

  it('approve_sends_its_mode_in_the_url_and_once_sends_none', async () => {
    const { fetchMock } = stubApi({ 'POST /api/threads/t1/approvals/u1/c1/grant': { status: 204 } })
    const chat = useChat()
    chat.currentThreadId = 't1'
    const urls = () => fetchMock.mock.calls.map((c) => String(c[0]))

    await chat.approve(a, 'turn')
    await chat.approve(a, 'always')
    await chat.approve(a, 'once')
    await chat.approve(a)

    expect(urls()).toEqual([
      '/api/threads/t1/approvals/u1/c1/grant?mode=turn',
      '/api/threads/t1/approvals/u1/c1/grant?mode=always',
      '/api/threads/t1/approvals/u1/c1/grant',
      '/api/threads/t1/approvals/u1/c1/grant',
    ])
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

  it('a_reload_after_a_refusal_never_lands_in_another_thread', async () => {
    const t2Card = { ...a, callId: 'c9' }
    const { release } = stubApiDeferred(
      {
        'POST /api/threads/t1/approvals/u1/c1/grant': { status: 409, body: { title: 'This approval has expired.' } },
        'GET /api/threads/t2/messages': { status: 200, body: [] },
        'GET /api/threads/t2/approvals': { status: 200, body: [t2Card] },
      },
      'GET /api/threads/t1/approvals',
    )
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    const pending = chat.approve(a)
    await flush() // the 409 settles; the reload of t1's list is now in flight
    await chat.openThread('t2') // switch threads while the reload is in flight
    release({ status: 200, body: [a] }) // t1's list resolves late, with t1's card
    await pending
    await flush()

    // t2 keeps its own card; t1's late list never lands here.
    expect(chat.approvals).toEqual([t2Card])
  })

  it('a_failed_approval_load_keeps_the_cards', async () => {
    const stub = stubApi({
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [a] },
    })
    const chat = useChat()
    await chat.openThread('t1')
    expect(chat.approvals).toHaveLength(1)

    // Reconnecting reloads the open thread: from now on the approvals request fails.
    stub.fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
      stub.calls.push(key)
      if (key === 'GET /api/threads/t1/approvals') return new Response(null, { status: 500 })
      return new Response(JSON.stringify([]), { status: 200, headers: { 'Content-Type': 'application/json' } })
    })

    await chat.openThread('t1', true)
    await flush()

    expect(chat.approvals).toEqual([a])
  })

  it('opening_a_thread_clears_old_cards_and_loads_its_own', async () => {
    stubApi({
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [a] },
      'GET /api/threads/t2/messages': { status: 200, body: [] },
      'GET /api/threads/t2/approvals': { status: 200, body: [{ ...a, callId: 'c2' }] },
    })
    const chat = useChat()
    await chat.openThread('t1')
    expect(chat.approvals).toEqual([a])

    await chat.openThread('t2')
    await flush()

    expect(chat.approvals).toEqual([{ ...a, callId: 'c2' }])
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

  it('declining_calls_the_deny_route_and_removes_the_card', async () => {
    const { calls } = stubApi({ 'POST /api/threads/t1/approvals/u1/c1/deny': { status: 204 } })
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    await chat.deny(a)

    expect(calls).toContain('POST /api/threads/t1/approvals/u1/c1/deny')
    expect(chat.timeline.filter((i) => i.kind === 'approval')).toHaveLength(0)
  })

  it('the_refused_approval_shows_the_servers_message', async () => {
    vi.mocked(toast.error).mockClear()
    stubApi({
      'POST /api/threads/t1/approvals/u1/c1/grant': { status: 409, body: { title: 'This approval has expired.' } },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
    })
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    await chat.approve(a)

    expect(toast.error).toHaveBeenCalledWith('This approval has expired.')
  })

  it('the_card_is_busy_while_the_decision_is_in_flight', async () => {
    const { release } = stubApiDeferred({}, 'POST /api/threads/t1/approvals/u1/c1/grant')
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onApprovalRequested({ ...a, threadId: 't1' })

    const pending = chat.approve(a)
    await flush()
    expect(chat.isPending(a)).toBe(true)

    release({ status: 204 })
    await pending
    expect(chat.isPending(a)).toBe(false)
  })

  it('a_tool_line_stays_while_another_call_is_still_running', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })

    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c2', tool: 'web_search' })

    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c1', outcome: 'Succeeded' })
    expect(chat.timeline.find((i) => i.kind === 'typing')?.tool).toBe('web_search')

    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c2', outcome: 'Succeeded' })
    expect(chat.timeline.find((i) => i.kind === 'typing')?.tool).toBeUndefined()
  })

  it('a_failed_turn_without_a_bubble_is_fully_forgotten', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' }) // no typing bubble yet
    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c1', outcome: 'Succeeded' })
    chat.onTurnFailed({ turnId: 'u1', message: "Jules couldn't answer just now." }) // no bubble

    // The turn is reset and runs the same call again under the same turn id:
    // the failed turn's entries must not swallow the tool line.
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })

    expect(chat.timeline.find((i) => i.kind === 'typing')?.tool).toBe('web_fetch')
  })

  it('tool_finished_before_started_leaves_no_stuck_tool_line', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })

    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c1', outcome: 'Succeeded' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })

    expect(chat.timeline.find((i) => i.kind === 'typing')?.tool).toBeUndefined()
  })

  it('a_tool_starting_keeps_the_streamed_text_as_narration', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'let me check' })

    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })

    expect(chat.timeline.find((i) => i.kind === 'typing')).toMatchObject({ text: '', tool: 'web_fetch', narration: ['let me check'] })
  })

  it('two_rounds_of_narration_give_two_lines', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'Checking the forecast.' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })
    chat.onToolFinished({ threadId: 't1', turnId: 'u1', callId: 'c1', outcome: 'Succeeded' })
    chat.onTurnDelta({ turnId: 'u1', text: 'Now the radar.' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c2', tool: 'web_fetch' })
    // A parallel call with nothing streamed adds no empty line.
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c3', tool: 'terminal' })

    expect(chat.timeline.find((i) => i.kind === 'typing')).toMatchObject({ text: '', narration: ['Checking the forecast.', 'Now the radar.'] })
  })

  it('a_completed_turn_removes_the_work_log', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'let me check' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })

    chat.onTurnCompleted({ turnId: 'u1' })

    expect(chat.timeline.find((i) => i.kind === 'typing')).toBeUndefined()
  })

  it('a_reset_clears_the_narration_too', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    chat.onTurnDelta({ turnId: 'u1', text: 'let me check' })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'web_fetch' })
    chat.onTurnDelta({ turnId: 'u1', text: 'partial' })

    chat.onTurnReset({ turnId: 'u1' })

    expect(chat.timeline.find((i) => i.kind === 'typing')).toMatchObject({ text: '', narration: [] })
  })
})
