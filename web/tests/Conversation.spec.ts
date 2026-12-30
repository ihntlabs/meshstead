import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'
import Conversation from '@/features/chat/components/Conversation.vue'
import { setPendingDraft } from '@/features/chat/lib/pendingDraft'
import { useChat } from '@/features/chat/store'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

function seededQueryClient() {
  const qc = testQueryClient()
  qc.setQueryData(keys.voice.status(), { sttEnabled: false, ttsEnabled: false, maxAudioBytes: 25 * 1024 * 1024 })
  qc.setQueryData(keys.chat.previewConfig(), { enabled: false, wildcard: false })
  qc.setQueryData(keys.gifs.status(), { enabled: false })
  return qc
}

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

// jsdom has no layout: give the conversation's scroll-following a no-op to call.
Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

const a1 = {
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
const a2 = { ...a1, turnId: 'u2', callId: 'c2' }

function withStore(approvals: unknown[]) {
  const pinia = createPinia()
  setActivePinia(pinia)
  const chat = useChat()
  chat.currentThreadId = 't1'
  chat.approvals = approvals as never
  return { pinia, chat }
}

const button = (wrapper: ReturnType<typeof mount>, text: string) => {
  const found = wrapper.findAll('button').find((b) => b.text() === text)
  if (!found) throw new Error(`no button "${text}"`)
  return found
}

describe('Conversation', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('the_card_buttons_call_the_store_actions', async () => {
    stubApi({
      'POST /api/threads/t1/approvals/u1/c1/grant': { status: 204 },
      'POST /api/threads/t1/approvals/u2/c2/deny': { status: 204 },
    })
    const { pinia, chat } = withStore([a1, a2])
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })

    const approveSpy = vi.spyOn(chat, 'approve')
    const denySpy = vi.spyOn(chat, 'deny')

    await button(wrapper, 'Approve once').trigger('click')
    await button(wrapper, "Deny").trigger('click')
    await flush()

    expect(approveSpy).toHaveBeenCalledWith(a1)
    expect(denySpy).toHaveBeenCalledWith(a2)
    expect(wrapper.findAll('button').map((b) => b.text())).not.toContain('Approve once')
  })

  it('allow_for_this_reply_and_always_allow_reach_the_store_with_their_modes', async () => {
    const wide = { ...a1, canAllowTurn: true, turnLabel: 'Clear it again', canAlwaysAllow: true, standingLabel: 'Clear a shopping list' }
    const { pinia, chat } = withStore([wide])
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
    const approveSpy = vi.spyOn(chat, 'approve').mockResolvedValue(true)

    await button(wrapper, 'Allow for this reply').trigger('click')
    await button(wrapper, 'Always allow').trigger('click')
    await button(wrapper, 'Approve once').trigger('click')

    // A mislabelled click that became a standing rule is the failure that matters: pin each mode exactly.
    expect(approveSpy.mock.calls).toEqual([[wide, 'turn'], [wide, 'always'], [wide]])
  })

  it('the_card_is_disabled_while_the_decision_is_in_flight', async () => {
    stubApiDeferred({}, 'POST /api/threads/t1/approvals/u1/c1/grant')
    const { pinia } = withStore([a1])
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })

    await button(wrapper, 'Approve once').trigger('click')
    await flush()

    expect(button(wrapper, 'Approve once').attributes('disabled')).toBeDefined()
    expect(button(wrapper, "Deny").attributes('disabled')).toBeDefined()
  })

  it('words_left_for_the_open_room_are_typed_into_the_composer_once_and_only_there', async () => {
    const { pinia, chat } = withStore([])
    chat.currentRoomId = 'other-room'
    setPendingDraft('room-1', "Change the job 'Weekly summary': ")
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
    await flush()
    const box = () => wrapper.get('textarea').element as HTMLTextAreaElement

    // Another room is open: nothing is typed.
    expect(box().value).toBe('')

    // The room it was left for opens: the words are there, once.
    chat.currentRoomId = 'room-1'
    await flush()
    expect(box().value).toBe("Change the job 'Weekly summary': ")
    box().value = ''
    box().dispatchEvent(new Event('input'))
    chat.currentRoomId = 'other-room'
    await flush()
    chat.currentRoomId = 'room-1'
    await flush()
    expect(box().value).toBe('')
  })

  it('pressing_it_sends_the_agent_away', async () => {
    const { calls } = stubApi({ 'POST /api/threads/t1/agents/jules/send-away': { status: 204 } })
    const { pinia, chat } = withStore([{ ...a1, listening: true }])
    chat.agents = [{ id: 'jules', displayName: 'Jules' }] // its name is not its id, so the call must use the id
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules', listening: true })
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })

    // The working bubble above the card, and the card: each is the same call, for this thread and this agent.
    const buttons = wrapper.findAll('[data-send-away]')
    expect(buttons.map((b) => b.text())).toEqual(['Dismiss', 'Dismiss Jules'])
    await buttons[0]!.trigger('click')
    await flush()
    await buttons[1]!.trigger('click')
    await flush()

    expect(calls).toEqual(['POST /api/threads/t1/agents/jules/send-away', 'POST /api/threads/t1/agents/jules/send-away'])
  })

  it('pressing_stop_stops_the_running_turn_and_a_failure_lets_it_be_pressed_again', async () => {
    const { calls } = stubApi({ 'POST /api/threads/t1/turns/u1/stop': { status: 500 } })
    const { pinia, chat } = withStore([])
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })

    await wrapper.get('[data-stop]').trigger('click')
    await flush()

    expect(calls).toEqual(['POST /api/threads/t1/turns/u1/stop'])
    expect(wrapper.get('[data-stop]').text()).toBe('Stop')
    expect(wrapper.get('[data-stop]').attributes('disabled')).toBeUndefined()
  })

  it('a_named_turn_has_no_send_away_on_its_bubble_or_card', () => {
    const { pinia, chat } = withStore([{ ...a1, listening: false }])
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })

    expect(wrapper.find('article[aria-label="jules is answering"]').exists()).toBe(true)
    expect(wrapper.find('[data-send-away]').exists()).toBe(false)
  })

  it('the_conversation_hands_the_bubble_its_start_and_step', () => {
    const { pinia, chat } = withStore([])
    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules', startedAt: new Date(Date.now() - 4 * 60_000 - 5_000).toISOString() })
    chat.onToolStarted({ threadId: 't1', turnId: 'u1', callId: 'c1', tool: 'terminal', step: 3 })
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })

    expect(wrapper.get('.step-now').text()).toBe('Using terminal… · step 3 · 4 min')
  })

  it('a_checkpoint_reload_emits_checkpoints_changed_for_the_files_panel', async () => {
    const { pinia, chat } = withStore([])
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
    const cp = (turnId: string) => ({ turnId, agent: 'jules', createdAt: '2026-11-10T12:15:00Z', undone: false, canUndo: true, canRedo: false, alsoUndoes: [], whyNot: null })

    chat.checkpoints = [cp('u1')] as never
    await flush()
    chat.checkpoints = [cp('u2'), cp('u1')] as never
    await flush()

    expect(wrapper.emitted('checkpointsChanged')).toHaveLength(2)
  })

  it('shows_the_off_record_banner_above_the_composer_while_off_the_record', async () => {
    const { pinia, chat } = withStore([])
    chat.threads = [{ id: 't1', title: 'Chat', startedAt: '2026-11-10T12:00:00Z', listening: [], canDelete: false, offRecord: false }]
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })

    expect(wrapper.find('[data-off-record]').exists()).toBe(false)
    chat.setThreadOffRecord('t1', true)
    await flush()
    expect(wrapper.get('[data-off-record]').text()).toBe('Off the record: nothing said here is remembered.')
    chat.setThreadOffRecord('t1', false)
    await flush()
    expect(wrapper.find('[data-off-record]').exists()).toBe(false)
  })

  it('shows_yolo_status_banner_and_turns_off_own_yolo', async () => {
    const { calls } = stubApi({ 'PUT /api/threads/t1/yolo': { status: 200, body: { active: false, until: null } } })
    const { pinia, chat } = withStore([])
    useSession().me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Org' }
    const until = new Date(Date.now() + 3600_000).toISOString()
    chat.threads = [{ id: 't1', title: 'Chat', startedAt: '2026-11-10T12:00:00Z', listening: [], canDelete: false, yolo: [{ personId: 'p1', until }] }]

    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
    expect(wrapper.get('[data-yolo-status]').text()).toContain('Auto-approve on until')

    await wrapper.get('[data-yolo-off]').trigger('click')
    await flush()
    expect(calls).toEqual(['PUT /api/threads/t1/yolo'])
    expect(wrapper.find('[data-yolo-status]').exists()).toBe(false)
  })

  it('streaming_does_not_yank_scroll_when_scrolled_up_and_snaps_on_thread_change', async () => {
    const { pinia, chat } = withStore([])
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
    const scrollerEl = wrapper.get('.overflow-y-auto').element as HTMLElement
    Object.defineProperty(scrollerEl, 'scrollHeight', { value: 1000, configurable: true })
    Object.defineProperty(scrollerEl, 'clientHeight', { value: 400, configurable: true })
    Object.defineProperty(scrollerEl, 'scrollTop', { value: 100, writable: true, configurable: true })
    const scrollSpy = vi.fn()
    scrollerEl.scrollTo = scrollSpy

    await wrapper.get('.overflow-y-auto').trigger('scroll')
    expect(wrapper.find('button[aria-label="Jump to the latest message"]').exists()).toBe(true)

    chat.onTurnStarted({ turnId: 'u1', threadId: 't1', agent: 'jules' })
    await flush()
    chat.onTurnDelta({ turnId: 'u1', text: 'Streaming token...' })
    await flush()

    expect(scrollSpy).not.toHaveBeenCalled()

    chat.currentThreadId = 't2'
    await flush()
    expect(scrollSpy).toHaveBeenCalledWith({ top: 1000, behavior: 'auto' })
  })

  it('shows_escalate_button_only_for_original_speaker_and_updates_via_v_memo', async () => {
    const room = { id: 'r1', kind: 'Shared' as const, name: 'General', people: ['p1', 'p2'], agents: ['jules'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null }
    const agents = [{ id: 'jules', displayName: 'Jules', hasEscalationModel: true, escalationModelLabel: 'claude-sonnet-4-6' }]
    const { release } = stubApiDeferred(
      {
        'GET /api/rooms': { status: 200, body: [room] },
        'GET /api/people': { status: 200, body: [] },
        'GET /api/agents': { status: 200, body: agents },
        'GET /api/threads/t1/remembered': { status: 200, body: [] },
      },
      'POST /api/threads/t1/turns/turn-1/escalate',
    )
    const pinia = createPinia()
    setActivePinia(pinia)
    useSession().me = { personId: 'p1', displayName: 'Jeff', role: 'Member', orgName: 'Org' }
    const chat = useChat()
    await flush()
    chat.currentThreadId = 't1'
    chat.rooms = [room]
    chat.currentRoomId = 'r1'
    chat.agents = agents
    chat.messages = [
      { messageId: 'q1', threadId: 't1', authorKind: 'Person', authorId: 'p1', authorName: 'Jeff', text: 'Explain this', at: '2026-11-10T12:00:00Z', turnId: null },
      { messageId: 'a1', threadId: 't1', authorKind: 'Agent', authorId: 'jules', authorName: 'Jules', text: 'Short answer', at: '2026-11-10T12:00:05Z', turnId: 'turn-1', inReplyTo: 'q1' },
      { messageId: 'q2', threadId: 't1', authorKind: 'Person', authorId: 'p2', authorName: 'Alex', text: 'Other prompt', at: '2026-11-10T12:01:00Z', turnId: null },
      { messageId: 'a2', threadId: 't1', authorKind: 'Agent', authorId: 'jules', authorName: 'Jules', text: 'Other answer', at: '2026-11-10T12:01:05Z', turnId: 'turn-2', inReplyTo: 'q2' },
      { messageId: 'a3', threadId: 't1', authorKind: 'Agent', authorId: 'jules', authorName: 'Jules', text: 'Escalated answer', at: '2026-11-10T12:02:05Z', turnId: 'turn-3', inReplyTo: 'q1', fallback: 'Escalated to claude-sonnet-4-6 from haiku: retried with stronger model.' },
    ]

    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
    try {
      await flush()
      await flush()

      // Non-speaker (a2) and already-escalated (a3) replies must not expose Retry with stronger model.
      const a2Article = wrapper.get('[data-message-id="a2"]')
      await a2Article.get('[data-more-actions]').trigger('click')
      expect(a2Article.find('[data-escalate-turn]').exists()).toBe(false)
      await a2Article.get('[data-more-actions]').trigger('click')

      const a3Article = wrapper.get('[data-message-id="a3"]')
      await a3Article.get('[data-more-actions]').trigger('click')
      expect(a3Article.find('[data-escalate-turn]').exists()).toBe(false)
      await a3Article.get('[data-more-actions]').trigger('click')

      const a1Article = wrapper.get('[data-message-id="a1"]')
      await a1Article.get('[data-more-actions]').trigger('click')
      const escalateBtns = wrapper.findAll('[data-escalate-turn]')
      expect(escalateBtns).toHaveLength(1)
      expect(escalateBtns[0]!.text()).toContain('Retry with claude-sonnet-4-6')

      await escalateBtns[0]!.trigger('click')
      await flush()

      // v-memo must update the button to disabled/busy while in flight.
      await a1Article.get('[data-more-actions]').trigger('click')
      expect(wrapper.get('[data-escalate-turn]').attributes('disabled')).toBeDefined()
      expect(wrapper.get('[data-escalate-turn]').text()).toContain('Retrying…')

      release({ status: 202, body: { turnId: 'turn-esc-1' } })
      await flush()
      await flush()

      expect(wrapper.get('[data-escalate-turn]').attributes('disabled')).toBeUndefined()
    } finally {
      wrapper.unmount()
    }
  })

  it('snaps_to_bottom_when_loadingThread_finishes_even_if_messages_arrived_while_loading', async () => {
    const { pinia, chat } = withStore([])
    chat.currentThreadId = 't1'
    chat.loadingThread = true
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
    try {
      const scrollerEl = wrapper.get('.overflow-y-auto').element as HTMLElement
      let height = 240
      Object.defineProperty(scrollerEl, 'scrollHeight', { get: () => height, configurable: true })
      Object.defineProperty(scrollerEl, 'clientHeight', { value: 400, configurable: true })
      Object.defineProperty(scrollerEl, 'scrollTop', { value: 0, writable: true, configurable: true })
      const scrollSpy = vi.fn((opts?: ScrollToOptions) => {
        if (opts && typeof opts.top === 'number') scrollerEl.scrollTop = opts.top
      })
      scrollerEl.scrollTo = scrollSpy as unknown as typeof scrollerEl.scrollTo

      chat.currentThreadId = 't2'
      chat.messages = [
        { messageId: 'm1', threadId: 't2', authorKind: 'Person', authorId: 'p1', authorName: 'Jeff', text: 'First', at: '2026-11-10T12:00:00Z', turnId: null },
        { messageId: 'm2', threadId: 't2', authorKind: 'Agent', authorId: 'jules', authorName: 'Jules', text: 'Reply', at: '2026-11-10T12:00:05Z', turnId: 'u1' },
      ]
      await flush()
      expect(scrollSpy).not.toHaveBeenCalled()

      height = 1400
      chat.loadingThread = false
      await flush()
      expect(scrollSpy).toHaveBeenCalledWith({ top: 1400, behavior: 'auto' })
      expect(scrollerEl.scrollTop).toBe(1400)
    } finally {
      wrapper.unmount()
    }
  })

  it('keeps_pinned_to_bottom_on_post_load_resize_until_user_scrolls_up', async () => {
    const observers: ResizeObserverCallback[] = []
    const origRO = globalThis.ResizeObserver
    vi.stubGlobal(
      'ResizeObserver',
      class {
        constructor(cb: ResizeObserverCallback) {
          observers.push(cb)
        }
        observe() {}
        unobserve() {}
        disconnect() {}
      },
    )
    try {
      const { pinia } = withStore([])
      const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
      try {
        const scrollerEl = wrapper.get('.overflow-y-auto').element as HTMLElement
        let height = 1200
        Object.defineProperty(scrollerEl, 'scrollHeight', { get: () => height, configurable: true })
        Object.defineProperty(scrollerEl, 'clientHeight', { value: 400, configurable: true })
        Object.defineProperty(scrollerEl, 'scrollTop', { value: 800, writable: true, configurable: true })
        const scrollSpy = vi.fn((opts?: ScrollToOptions) => {
          if (opts && typeof opts.top === 'number') scrollerEl.scrollTop = opts.top
        })
        scrollerEl.scrollTo = scrollSpy as unknown as typeof scrollerEl.scrollTo

        height = 1520
        for (const cb of observers) cb([], {} as ResizeObserver)
        expect(scrollSpy).toHaveBeenCalledWith({ top: 1520, behavior: 'auto' })

        scrollSpy.mockClear()
        scrollerEl.scrollTop = 100
        await wrapper.get('.overflow-y-auto').trigger('scroll')

        height = 1800
        for (const cb of observers) cb([], {} as ResizeObserver)
        expect(scrollSpy).not.toHaveBeenCalled()
      } finally {
        wrapper.unmount()
      }
    } finally {
      vi.stubGlobal('ResizeObserver', origRO)
    }
  })

  it('jumpToLatest_hides_button_immediately_and_finishes_on_scrollend', async () => {
    const { pinia } = withStore([])
    const wrapper = mount(Conversation, { global: { plugins: [pinia, queryPlugin(seededQueryClient())] }, attachTo: document.body })
    try {
      const scrollerEl = wrapper.get('.overflow-y-auto').element as HTMLElement
      let height = 1600
      Object.defineProperty(scrollerEl, 'scrollHeight', { get: () => height, configurable: true })
      Object.defineProperty(scrollerEl, 'clientHeight', { value: 400, configurable: true })
      Object.defineProperty(scrollerEl, 'scrollTop', { value: 100, writable: true, configurable: true })
      const scrollSpy = vi.fn()
      scrollerEl.scrollTo = scrollSpy

      await wrapper.get('.overflow-y-auto').trigger('scroll')
      const jumpBtn = wrapper.get('button[aria-label="Jump to the latest message"]')
      await jumpBtn.trigger('click')
      await flush()

      expect(scrollSpy).toHaveBeenCalledWith({ top: 1600, behavior: 'smooth' })
      expect(wrapper.find('button[aria-label="Jump to the latest message"]').exists()).toBe(false)

      // Intermediate smooth-scroll progress stays hidden.
      scrollerEl.scrollTop = 500
      await wrapper.get('.overflow-y-auto').trigger('scroll')
      expect(wrapper.find('button[aria-label="Jump to the latest message"]').exists()).toBe(false)

      // If height grew while scrolling smoothly, scrollend tops off to the true bottom.
      height = 1750
      scrollerEl.scrollTop = 1200
      scrollerEl.dispatchEvent(new Event('scrollend'))
      await flush()
      expect(scrollSpy).toHaveBeenLastCalledWith({ top: 1750, behavior: 'auto' })
    } finally {
      wrapper.unmount()
    }
  })
})
