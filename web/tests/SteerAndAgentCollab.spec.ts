import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import type { ChatMessage, Room, RunningTurn, Thread } from '@/features/chat/types'

const hubHandlers: Record<string, (payload: unknown) => void> = {}

vi.mock('@/shared/realtime/hub', () => ({
  createHub: (handlers: Record<string, (payload: unknown) => void>) => {
    Object.assign(hubHandlers, handlers)
    return {
      start: vi.fn().mockResolvedValue(undefined),
      join: vi.fn().mockResolvedValue(undefined),
      leave: vi.fn().mockResolvedValue(undefined),
      stop: vi.fn().mockResolvedValue(undefined),
    }
  },
}))

vi.mock('vue-sonner', () => ({
  toast: {
    info: vi.fn(),
    success: vi.fn(),
    error: vi.fn(),
  },
}))

import Composer from '@/features/chat/components/Composer.vue'
import Conversation from '@/features/chat/components/Conversation.vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import TypingBubble from '@/features/chat/components/TypingBubble.vue'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'

type FetchMockReply = { status: number; body?: unknown }
type FetchRouteHandler = FetchMockReply | ((body: unknown) => FetchMockReply)

function stubFetch(routes: Record<string, FetchRouteHandler>) {
  const calls: { method: string; path: string; body: unknown }[] = []
  const mock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input.toString()
    const method = (init?.method ?? 'GET').toUpperCase()
    const path = url.split('?')[0]!
    const key = `${method} ${url}`
    const pathKey = `${method} ${path}`
    const rawBody = typeof init?.body === 'string' ? JSON.parse(init.body) : undefined
    calls.push({ method, path, body: rawBody })

    const handler = routes[key] ?? routes[pathKey]
    if (!handler) {
      return new Response(JSON.stringify(method === 'GET' ? [] : {}), {
        status: method === 'GET' ? 200 : 204,
        headers: { 'Content-Type': 'application/json' },
      })
    }
    const reply = typeof handler === 'function' ? handler(rawBody) : handler
    return new Response(reply.body !== undefined ? JSON.stringify(reply.body) : null, {
      status: reply.status,
      headers: { 'Content-Type': 'application/json' },
    })
  })
  vi.stubGlobal('fetch', mock)
  return calls
}

function queryPlugin(): [typeof VueQueryPlugin, { queryClient: QueryClient }] {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return [VueQueryPlugin, { queryClient: client }]
}

function makeRoom(overrides: Partial<Room> = {}): Room {
  return {
    id: 'r1',
    kind: 'Shared',
    name: 'Engineering',
    agents: ['bill', 'ada'],
    people: ['p1'],
    owner: 'p1',
    canManage: true,
    archivedAt: null,
    archivedBy: null,
    ...overrides,
  }
}

function makeThread(overrides: Partial<Thread> = {}): Thread {
  return {
    id: 't1',
    title: 'Thread One',
    startedAt: '2026-12-06T10:00:00Z',
    listening: [],
    canDelete: true,
    ...overrides,
  }
}

async function settle() {
  await flushPromises()
  await flushPromises()
}

describe('Slices 2 & 3: /steer + Agent-to-Agent @tagging', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    useSession().me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Acme' }
    for (const k of Object.keys(hubHandlers)) delete hubHandlers[k]
    Element.prototype.scrollTo = vi.fn()
    vi.clearAllMocks()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('store.steerTurn posts to /steer, appends note idempotently, and dedupes with SignalR turnSteered', async () => {
    const calls = stubFetch({
      'GET /api/rooms': { status: 200, body: [makeRoom()] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'bill', displayName: 'Bill' }] },
      'GET /api/rooms/r1/threads': { status: 200, body: [makeThread()] },
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [] },
      'GET /api/threads/t1/activity': { status: 200, body: { threadId: 't1', subagentRuns: [], processes: [] } },
      'POST /api/threads/t1/turns/turn-1/steer': {
        status: 200,
        body: {
          turnId: 'turn-1',
          by: 'p1',
          byName: 'Jeff',
          text: 'use TypeScript',
          at: '2026-12-06T10:01:00Z',
        },
      },
    })

    const chat = useChat()
    await chat.loadDirectory()
    await chat.openRoom('r1')
    await chat.openThread('t1')

    chat.onTurnStarted({ turnId: 'turn-1', threadId: 't1', agent: 'bill' })
    await chat.steerTurn('turn-1', 'use TypeScript')

    const steerCall = calls.find((c) => c.method === 'POST' && c.path === '/api/threads/t1/turns/turn-1/steer')
    expect(steerCall?.body).toEqual({ text: 'use TypeScript' })

    const bubble = () => chat.timeline.find((i) => i.kind === 'typing' && i.turnId === 'turn-1')
    expect(bubble()).toMatchObject({
      steering: [{ by: 'p1', byName: 'Jeff', text: 'use TypeScript', at: '2026-12-06T10:01:00Z' }],
    })

    // Duplicate SignalR turnSteered event for same note is ignored
    hubHandlers.turnSteered?.({
      threadId: 't1',
      turnId: 'turn-1',
      by: 'p1',
      byName: 'Jeff',
      text: 'use TypeScript',
      at: '2026-12-06T10:01:00Z',
    })
    expect((bubble() as Extract<NonNullable<ReturnType<typeof bubble>>, { kind: 'typing' }>).steering).toHaveLength(1)

    // New SignalR turnSteered event is appended; different thread is ignored
    hubHandlers.turnSteered?.({
      threadId: 'other-thread',
      turnId: 'turn-1',
      by: 'p1',
      byName: 'Jeff',
      text: 'wrong thread',
      at: '2026-12-06T10:02:00Z',
    })
    hubHandlers.turnSteered?.({
      threadId: 't1',
      turnId: 'turn-1',
      by: 'p1',
      byName: 'Jeff',
      text: 'add unit tests',
      at: '2026-12-06T10:02:00Z',
    })
    expect((bubble() as Extract<NonNullable<ReturnType<typeof bubble>>, { kind: 'typing' }>).steering).toHaveLength(2)
  })

  it('reconcileRunning initializes steering notes from RunningTurn.steering on thread open', async () => {
    const running: RunningTurn[] = [
      {
        turnId: 'turn-9',
        agent: 'bill',
        listening: false,
        startedAt: '2026-12-06T10:00:00Z',
        step: 2,
        tool: 'bash',
        steering: [{ by: 'p1', byName: 'Jeff', text: 'keep it brief', at: '2026-12-06T10:00:30Z' }],
      },
    ]
    stubFetch({
      'GET /api/rooms': { status: 200, body: [makeRoom()] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'bill', displayName: 'Bill' }] },
      'GET /api/rooms/r1/threads': { status: 200, body: [makeThread()] },
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': { status: 200, body: running },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [] },
      'GET /api/threads/t1/activity': { status: 200, body: { threadId: 't1', subagentRuns: [], processes: [] } },
    })

    const chat = useChat()
    await chat.loadDirectory()
    await chat.openRoom('r1')
    await chat.openThread('t1')

    const bubble = chat.timeline.find((i) => i.kind === 'typing' && i.turnId === 'turn-9')
    expect(bubble).toMatchObject({
      steering: [{ by: 'p1', byName: 'Jeff', text: 'keep it brief', at: '2026-12-06T10:00:30Z' }],
    })
  })

  it('Composer fills textarea and focuses instead of submitting when picking a needsArgument slash command', async () => {
    const wrapper = mount(Composer, {
      attachTo: document.body,
      props: {
        commands: [
          { command: '/steer ', description: 'Steer the active agent turn mid-flight', needsArgument: true },
          { command: '/stop', description: 'Stop the active turn' },
        ],
      },
    })

    const textarea = wrapper.find('textarea')
    await textarea.setValue('/st')
    await textarea.trigger('input')
    await settle()

    // Press Enter on /steer (first match) -> fills draft instead of emitting send
    await textarea.trigger('keydown', { key: 'Enter' })
    await settle()

    expect(wrapper.emitted('send')).toBeUndefined()
    expect((textarea.element as HTMLTextAreaElement).value).toBe('/steer ')
    expect(document.activeElement).toBe(textarea.element)

    // Clicking option in SlashCommandMenu also fills draft instead of submitting
    await textarea.setValue('/steer')
    await textarea.trigger('input')
    await settle()
    const option = wrapper.find('[role="option"]')
    await option.trigger('mousedown')
    await settle()

    expect(wrapper.emitted('send')).toBeUndefined()
    expect((textarea.element as HTMLTextAreaElement).value).toBe('/steer ')

    // Non-needsArgument command (/stop) still submits on Enter
    await textarea.setValue('/stop')
    await textarea.trigger('input')
    await settle()
    await textarea.trigger('keydown', { key: 'Enter' })
    expect(wrapper.emitted('send')).toEqual([['/stop']])

    wrapper.unmount()
  })

  it('TypingBubble renders Steer button, emits steer, and renders steering notes in worklog', async () => {
    const wrapper = mount(TypingBubble, {
      props: {
        agentName: 'Bill',
        text: '',
        steering: [{ by: 'p1', byName: 'Jeff', text: 'use Vitest', at: '2026-12-06T10:01:00Z' }],
      },
    })

    const steerBtn = wrapper.find('[data-steer]')
    expect(steerBtn.exists()).toBe(true)
    await steerBtn.trigger('click')
    expect(wrapper.emitted('steer')).toHaveLength(1)

    const note = wrapper.find('[data-steering-note]')
    expect(note.exists()).toBe(true)
    expect(note.text()).toContain('Steered by Jeff: use Vitest')

    // Neutral bubble hides Steer button
    await wrapper.setProps({ neutral: true })
    expect(wrapper.find('[data-steer]').exists()).toBe(false)
  })

  it('Conversation pre-fills /steer @agent when multiple turns are running and passes replyToAgentName to MessageView', async () => {
    const chat = useChat()
    chat.agents = [
      { id: 'bill', displayName: 'Bill' },
      { id: 'ada', displayName: 'Ada' },
    ]
    chat.rooms = [makeRoom()]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'

    const m1: ChatMessage = {
      messageId: 'm1',
      threadId: 't1',
      authorKind: 'Agent',
      authorId: 'bill',
      authorName: 'Bill',
      text: 'Passing to @ada',
      at: '2026-12-06T10:00:00Z',
      turnId: 'turn-0',
    }
    const m2: ChatMessage = {
      messageId: 'm2',
      threadId: 't1',
      authorKind: 'Agent',
      authorId: 'ada',
      authorName: 'Ada',
      text: 'Got it, taking over.',
      at: '2026-12-06T10:00:05Z',
      turnId: 'turn-0b',
      inReplyTo: 'm1',
      agentHop: 1,
    }
    chat.onMessagePosted(m1)
    chat.onMessagePosted(m2)
    chat.onTurnStarted({ turnId: 'turn-1', threadId: 't1', agent: 'bill' })
    chat.onTurnStarted({ turnId: 'turn-2', threadId: 't1', agent: 'ada' })

    const wrapper = mount(Conversation, {
      global: { plugins: [queryPlugin()] },
    })
    await settle()

    const handoff = wrapper.find('[data-agent-handoff]')
    expect(handoff.exists()).toBe(true)
    expect(handoff.text()).toBe('replied to Bill')

    const steerButtons = wrapper.findAll('[data-steer]')
    expect(steerButtons).toHaveLength(2)
    await steerButtons[1]!.trigger('click')
    await settle()

    const textarea = wrapper.find('textarea')
    expect((textarea.element as HTMLTextAreaElement).value).toBe('/steer @ada ')
  })

  it('MessageView renders fallback agent handoff badge when agentHop > 0 without inReplyTo', () => {
    const wrapper = mount(MessageView, {
      props: {
        message: {
          messageId: 'm3',
          threadId: 't1',
          authorKind: 'Agent',
          authorId: 'ada',
          authorName: 'Ada',
          text: 'Continuing work.',
          at: '2026-12-06T10:00:10Z',
          turnId: 'turn-3',
          agentHop: 1,
        },
        replyToAgentName: '',
      },
    })

    const badge = wrapper.find('[data-agent-handoff]')
    expect(badge.exists()).toBe(true)
    expect(badge.text()).toBe('agent handoff')
  })

  it('ChatPage intercepts /steer commands for empty, missing-arg, single-turn, and multi-turn @agent targets', async () => {
    const calls = stubFetch({
      'GET /api/rooms': { status: 200, body: [makeRoom()] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'bill', displayName: 'Bill' }, { id: 'ada', displayName: 'Ada' }] },
      'GET /api/rooms/r1/threads': { status: 200, body: [makeThread()] },
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [] },
      'GET /api/threads/t1/activity': { status: 200, body: { threadId: 't1', subagentRuns: [], processes: [] } },
      'POST /api/threads/t1/turns/turn-1/steer': {
        status: 200,
        body: { turnId: 'turn-1', by: 'p1', byName: 'Jeff', text: 'focus on tests', at: '2026-12-06T10:01:00Z' },
      },
      'POST /api/threads/t1/turns/turn-2/steer': {
        status: 200,
        body: { turnId: 'turn-2', by: 'p1', byName: 'Jeff', text: 'use TypeScript', at: '2026-12-06T10:02:00Z' },
      },
    })

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', component: { template: '<div />' } },
        { path: '/rooms/:roomId/threads/:threadId', component: ChatPage },
      ],
    })
    await router.push('/rooms/r1/threads/t1')
    await router.isReady()

    const wrapper = mount(ChatPage, {
      global: {
        plugins: [router, queryPlugin()],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
        },
      },
    })
    await settle()

    const chat = useChat()
    await chat.loadDirectory()
    const conv = wrapper.findComponent(Conversation)

    // 1. Nothing running
    conv.vm.$emit('send', '/steer use TypeScript')
    await settle()
    expect(toast.info).toHaveBeenCalledWith('No active response to steer.')

    // 2. Running turn, missing instruction
    chat.onTurnStarted({ turnId: 'turn-2', threadId: 't1', agent: 'ada' })
    await settle()
    conv.vm.$emit('send', '/steer')
    await settle()
    expect(toast.info).toHaveBeenCalledWith('Add an instruction after /steer, e.g. /steer use TypeScript')

    // 3. Single running turn -> steers it
    conv.vm.$emit('send', '/steer use TypeScript')
    await settle()
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/threads/t1/turns/turn-2/steer')).toBe(true)
    expect(toast.success).toHaveBeenCalledWith('Steered Ada.')

    // 4. Multiple running turns -> @bill prefix picks bill's turn and strips @bill
    chat.onTurnStarted({ turnId: 'turn-1', threadId: 't1', agent: 'bill' })
    await settle()
    conv.vm.$emit('send', '/steer @bill focus on tests')
    await settle()
    const billCall = calls.find((c) => c.method === 'POST' && c.path === '/api/threads/t1/turns/turn-1/steer')
    expect(billCall?.body).toEqual({ text: 'focus on tests' })
    expect(toast.success).toHaveBeenCalledWith('Steered Bill.')
  })

  it('shows Queued to continue instead of a second thinking spinner when an approval resolves behind an active turn', async () => {
    const chat = useChat()
    chat.agents = [{ id: 'codewriter', displayName: 'CodeWriter' }]
    chat.rooms = [makeRoom({ agents: ['codewriter'] })]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'

    chat.onTurnStarted({ turnId: 'turn-1', threadId: 't1', agent: 'codewriter' })
    chat.onTurnStarted({ turnId: 'turn-2', threadId: 't1', agent: 'codewriter' })
    chat.onApprovalRequested({
      threadId: 't1',
      turnId: 'turn-2',
      callId: 'c2',
      agent: 'codewriter',
      tool: 'knowledge_write',
      arguments: '{}',
      reason: 'write',
      owner: 'p1',
      ownerName: 'Jeff',
      target: 'room',
      canApprove: true,
      canDeny: true,
      requestedAt: '2026-12-08T10:00:00Z',
      expiresAt: '2026-12-09T10:00:00Z',
      canAllowTurn: true,
      canAlwaysAllow: false,
      standingLabel: null,
      turnLabel: null,
    })

    const wrapper = mount(Conversation, {
      global: { plugins: [queryPlugin()] },
    })
    await settle()

    expect(wrapper.text()).toContain('CodeWriter is thinking')
    expect(wrapper.text()).toContain('Waiting for your approval')

    // Approving turn-2 while turn-1 is still active marks turn-2 queued, not a second spinning "is thinking".
    chat.onApprovalResolved({
      threadId: 't1',
      turnId: 'turn-2',
      callId: 'c2',
      granted: true,
      reason: 'approved',
      by: 'p1',
      byName: 'Jeff',
    })
    await settle()

    expect(wrapper.text()).toContain('Queued to continue')
    expect(wrapper.text().match(/CodeWriter is thinking/g) ?? []).toHaveLength(1)

    // Once turn-1 completes and turn-2 resumes via onTurnStarted, turn-2 becomes the active thinking bubble.
    chat.onTurnCompleted({ turnId: 'turn-1' })
    chat.onTurnStarted({ turnId: 'turn-2', threadId: 't1', agent: 'codewriter' })
    await settle()

    expect(wrapper.text()).not.toContain('Queued to continue')
    expect(wrapper.text().match(/CodeWriter is thinking/g) ?? []).toHaveLength(1)
  })
})
