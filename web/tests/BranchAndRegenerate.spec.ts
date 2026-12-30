import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'
import Conversation from '@/features/chat/components/Conversation.vue'
import MessageAttemptBar from '@/features/chat/components/MessageAttemptBar.vue'
import MessageEditForm from '@/features/chat/components/MessageEditForm.vue'
import MessageReactionBar from '@/features/chat/components/MessageReactionBar.vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import StoppedTurnStrip from '@/features/chat/components/StoppedTurnStrip.vue'
import ThreadContinuationBanner from '@/features/chat/components/ThreadContinuationBanner.vue'
import ThreadList from '@/features/chat/components/ThreadList.vue'
import { attemptSlotKey, useChat } from '@/features/chat/store'
import type { ChatMessage, MessageAttempt, Thread } from '@/features/chat/types'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

const toastMock = vi.hoisted(() => Object.assign(vi.fn(), { info: vi.fn(), error: vi.fn(), success: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: toastMock }))
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

function seededQueryClient() {
  const qc = testQueryClient()
  qc.setQueryData(keys.voice.status(), { sttEnabled: false, ttsEnabled: false, maxAudioBytes: 25 * 1024 * 1024 })
  qc.setQueryData(keys.chat.previewConfig(), { enabled: false, wildcard: false })
  qc.setQueryData(keys.gifs.status(), { enabled: false })
  return qc
}

function makeMsg(overrides: Partial<ChatMessage> = {}): ChatMessage {
  return {
    messageId: 'm1',
    threadId: 't1',
    authorKind: 'Person',
    authorId: 'p1',
    authorName: 'Jeff',
    text: 'Hello',
    at: '2026-12-29T12:00:00Z',
    turnId: null,
    ...overrides,
  }
}

function makeAttempt(overrides: Partial<MessageAttempt> = {}): MessageAttempt {
  return {
    messageId: 'a1',
    turnId: 'turn-1',
    text: 'First reply',
    at: '2026-12-29T12:00:05Z',
    superseded: true,
    ...overrides,
  }
}

function makeThread(overrides: Partial<Thread> = {}): Thread {
  return {
    id: 't1',
    title: 'Main chat',
    startedAt: '2026-12-29T12:00:00Z',
    listening: [],
    canDelete: true,
    ...overrides,
  }
}

describe('G1 regenerate, edit-resend, and conversation branching UI', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    toastMock.mockClear()
    toastMock.success.mockClear()
    toastMock.error.mockClear()
    useSession().me = { personId: 'p1', displayName: 'Jeff', role: 'Member', orgName: 'Org' }
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
    vi.useRealTimers()
  })

  it('MessageReactionBar keeps bar opaque while overflow menu is open and renders mobile bottom sheet classes', async () => {
    const w = mount(MessageReactionBar, {
      props: { canBranch: true, canDelete: true, canRegenerate: true },
    })

    const bar = w.find('div')
    expect(bar.classes()).toContain('opacity-0')

    await w.get('[data-more-actions]').trigger('click')
    expect(bar.classes()).toContain('opacity-100')

    const menu = w.get('[role="menu"]')
    expect(menu.classes()).toContain('fixed')
    expect(menu.classes()).toContain('inset-x-2')
    expect(menu.classes()).toContain('bottom-2')
    expect(menu.classes()).toContain('sm:absolute')
    expect(menu.classes()).toContain('sm:bottom-full')

    expect(w.get('[data-branch-message]').text()).toContain('Branch from here')
    await w.get('[data-branch-message]').trigger('click')
    expect(w.emitted('branch')).toEqual([[]])
  })

  it('MessageReactionBar shows Regenerate tooltip for tail vs mid-thread and busy state', async () => {
    const tail = mount(MessageReactionBar, { props: { canRegenerate: true, regenerateBranches: false } })
    expect(tail.get('[data-regenerate-message]').attributes('title')).toBe('Regenerate reply')
    expect(tail.get('[data-regenerate-message]').text()).toContain('Regenerate')

    const older = mount(MessageReactionBar, { props: { canRegenerate: true, regenerateBranches: true } })
    expect(older.get('[data-regenerate-message]').attributes('title')).toBe('Branch from here and regenerate')

    const busy = mount(MessageReactionBar, { props: { canRegenerate: true, regenerating: true } })
    expect(busy.get('[data-regenerate-message]').attributes('disabled')).toBeDefined()
    expect(busy.get('[data-regenerate-message]').text()).toContain('Regenerating…')
  })

  it('MessageAttemptBar cycles attempts with 44px touch targets and shows Earlier attempt badge', async () => {
    const attempts = [
      makeAttempt({ messageId: 'a1', text: 'First' }),
      makeAttempt({ messageId: 'a2', text: 'Second', superseded: false }),
    ]
    const w = mount(MessageAttemptBar, {
      props: { attempts, activeMessageId: 'a1', superseded: true },
    })

    expect(w.get('[data-attempt-counter]').text()).toBe('1 / 2')
    expect(w.get('[data-attempt-superseded]').text()).toBe('Earlier attempt')
    expect(w.get('[data-attempt-prev]').attributes('disabled')).toBeDefined()
    expect(w.get('[data-attempt-prev]').classes()).toContain('pointer-coarse:min-h-11')
    expect(w.get('[data-attempt-next]').classes()).toContain('pointer-coarse:min-w-11')

    await w.get('[data-attempt-next]').trigger('click')
    expect(w.emitted('select')).toEqual([['a2']])

    const single = mount(MessageAttemptBar, {
      props: { attempts: [makeAttempt({ messageId: 'a1' })], activeMessageId: 'a1', superseded: true },
    })
    expect(single.get('[data-attempt-superseded]').text()).toBe('Previous reply')
    expect(single.find('[data-attempt-counter]').exists()).toBe(false)
  })

  it('MessageEditForm supports Save & resend, mid-thread branch hint, Ctrl+Enter shortcut, and skips autofocus on coarse pointers', async () => {
    const origMatchMedia = window.matchMedia
    window.matchMedia = vi.fn().mockReturnValue({ matches: true }) as unknown as typeof window.matchMedia
    const focusSpy = vi.spyOn(HTMLTextAreaElement.prototype, 'focus')
    try {
      const w = mount(MessageEditForm, {
        props: { initialText: 'Original', canResend: true, willBranchOnResend: true },
      })
      await flush()
      expect(focusSpy).not.toHaveBeenCalled()
      expect(w.get('[data-edit-branch-hint]').text()).toBe(
        'Resending from here starts a new branch so later messages stay intact.',
      )
      expect(w.text()).toContain('Enter to save')
      expect(w.text()).toContain('to resend')

      const textarea = w.get('textarea')
      await textarea.setValue('Updated prompt')
      await textarea.trigger('keydown', { key: 'Enter', ctrlKey: true })
      expect(w.emitted('resend')).toEqual([['Updated prompt']])

      await textarea.setValue('Second try')
      await w.get('[data-save-and-resend]').trigger('click')
      expect(w.emitted('resend')).toEqual([['Updated prompt'], ['Second try']])
    } finally {
      window.matchMedia = origMatchMedia
    }
  })

  it('MessageView switches displayed content and emits active attempt IDs across < 1 / 2 >', async () => {
    const attempts = [
      makeAttempt({ messageId: 'a1', turnId: 'turn-1', text: 'First draft', superseded: true }),
      makeAttempt({ messageId: 'a2', turnId: 'turn-2', text: 'Second draft', superseded: false }),
    ]
    const msg = makeMsg({
      messageId: 'a2',
      authorKind: 'Agent',
      authorId: 'jules',
      authorName: 'Jules',
      inReplyTo: 'q1',
      turnId: 'turn-2',
      text: 'Second draft',
      attempts,
    })

    const w = mount(MessageView, {
      props: {
        message: msg,
        selectedAttemptId: 'a1',
        canRegenerate: true,
        canBranch: true,
        branches: [{ threadId: 't-br', title: 'Side exploration', sourceMessageId: 'a1', at: '2026-12-29T12:05:00Z' }],
      },
    })

    expect(w.get('article').attributes('data-message-id')).toBe('a1')
    expect(w.text()).toContain('First draft')
    expect(w.get('[data-attempt-superseded]').text()).toBe('Earlier attempt')

    await w.get('[data-regenerate-message]').trigger('click')
    expect(w.emitted('regenerate')).toEqual([['turn-1']])

    await w.get('[data-more-actions]').trigger('click')
    await w.get('[data-branch-message]').trigger('click')
    expect(w.emitted('branch')).toEqual([['a1']])

    await w.get('[data-message-branch-link]').trigger('click')
    expect(w.emitted('selectThread')).toEqual([['t-br']])
  })

  it('store restores stashed attempt with original turnId on onTurnFailed and hides its parts while stashed', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.messages = [
      makeMsg({ messageId: 'q1', text: 'Prompt' }),
      makeMsg({ messageId: 'a1', authorKind: 'Agent', authorId: 'jules', authorName: 'Jules', inReplyTo: 'q1', turnId: 'turn-1', text: 'Original reply' }),
    ]
    chat.parts = {
      'turn-1': [{ threadId: 't1', turnId: 'turn-1', seq: 1, at: '2026-12-29T12:00:05Z', part: { partId: 'p1', kind: 'file', kindVersion: 1, callId: null, summary: 'report.md', data: {} } }],
    }

    chat.onMessageSuperseded({
      messageId: 'a1',
      threadId: 't1',
      kind: 'Regenerate',
      replacementTurnId: 'turn-2',
    })
    expect(chat.messages.map((m) => m.messageId)).toEqual(['q1'])
    expect(chat.stashedAttemptsByTurn.has('turn-2')).toBe(true)
    // While stashed, turn-1 parts must not float unanchored.
    expect(chat.historicalTimeline.filter((i) => i.kind === 'files')).toHaveLength(0)

    // No onTurnStarted called: typing[] does NOT contain turn-2!
    chat.onTurnFailed({ turnId: 'turn-2', message: 'Upstream 500' })
    expect(chat.stashedAttemptsByTurn.has('turn-2')).toBe(false)
    const restored = chat.messages.find((m) => m.messageId === 'a1')
    expect(restored?.superseded).toBe(true)
    // Original turnId preserved so its TurnParts re-anchor cleanly.
    expect(restored?.turnId).toBe('turn-1')
    expect(chat.historicalTimeline.filter((i) => i.kind === 'files').map((i) => i.turnId)).toEqual(['turn-1'])
  })

  it('store refreshes room threads before selecting the child branch on branchThread, regenerateTurn, and editAndResendMessage', async () => {
    const parent = makeThread({ id: 't1', title: 'Main chat' })
    const branch = makeThread({
      id: 't-branch',
      title: 'Main chat (branch)',
      branchedFromThreadId: 't1',
      branchedFromTitle: 'Main chat',
      branchedFromMessageId: 'q1',
    })
    const { calls } = stubApi({
      'POST /api/threads/t1/branch': {
        status: 201,
        body: { threadId: 't-branch', title: branch.title, branchedFromThreadId: 't1', branchedFromMessageId: 'q1' },
      },
      'POST /api/threads/t1/turns/turn-1/regenerate': {
        status: 201,
        body: { outcome: 'Branched', threadId: 't-branch', turnId: 'turn-br', branchTitle: branch.title, branchedFromThreadId: 't1', branchedFromMessageId: 'q1' },
      },
      'POST /api/threads/t1/messages/q1/resend': {
        status: 201,
        body: { outcome: 'Branched', threadId: 't-branch', messageId: 'q1-br', text: 'Edited', editedAt: '2026-12-29T12:10:00Z', queuedTurns: 1, branchTitle: branch.title, branchedFromThreadId: 't1', branchedFromMessageId: 'q1' },
      },
      'GET /api/rooms/r1/threads': {
        status: 200,
        body: [parent, branch],
      },
      'GET /api/threads/t-branch/messages': { status: 200, body: [] },
      'GET /api/threads/t-branch/approvals': { status: 200, body: [] },
      'GET /api/threads/t-branch/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t-branch/mcp-elicitations': { status: 200, body: [] },
      'GET /api/threads/t-branch/egress-approvals': { status: 200, body: [] },
      'GET /api/threads/t-branch/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-branch/files': { status: 200, body: [] },
      'GET /api/threads/t-branch/previews': { status: 200, body: [] },
      'GET /api/threads/t-branch/citations': { status: 200, body: [] },
      'GET /api/threads/t-branch/ui-parts': { status: 200, body: [] },
      'GET /api/threads/t-branch/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-branch/activity': { status: 200, body: { threadId: 't-branch', subagentRuns: [], processes: [] } },
    })

    const chat = useChat()
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [parent]

    await chat.branchThread('q1')
    const threadListCalls = calls.filter((c) => c === 'GET /api/rooms/r1/threads').length
    expect(threadListCalls).toBeGreaterThanOrEqual(1)
    expect(chat.currentThread?.id).toBe('t-branch')
    expect(chat.currentThread?.branchedFromThreadId).toBe('t1')

    chat.currentThreadId = 't1'
    chat.threads = [parent]
    await chat.regenerateTurn('turn-1')
    expect(calls.filter((c) => c === 'GET /api/rooms/r1/threads').length).toBeGreaterThan(threadListCalls)
    expect(chat.currentThread?.id).toBe('t-branch')

    const beforeResend = calls.filter((c) => c === 'GET /api/rooms/r1/threads').length
    chat.currentThreadId = 't1'
    chat.threads = [parent]
    await chat.editAndResendMessage('q1', 'Edited')
    expect(calls.filter((c) => c === 'GET /api/rooms/r1/threads').length).toBeGreaterThan(beforeResend)
    expect(chat.currentThread?.id).toBe('t-branch')
  })

  it('store in-place editAndResendMessage prunes attempts[], removes retired parts, and keeps stoppedTurns intact', async () => {
    stubApi({
      'POST /api/threads/t1/messages/q1/resend': {
        status: 200,
        body: {
          outcome: 'InPlace',
          threadId: 't1',
          messageId: 'q1',
          text: 'Updated prompt',
          editedAt: '2026-12-29T12:15:00Z',
          queuedTurns: 1,
          supersededMessageIds: ['a1', 'a2'],
        },
      },
    })

    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.stoppedTurns = [{ turnId: 'turn-other', agent: 'alex', agentName: 'Alex' }]
    chat.selectedAttemptBySlot = { 'q1:jules': 'a1' }
    chat.messages = [
      makeMsg({ messageId: 'q1', text: 'Old prompt' }),
      makeMsg({
        messageId: 'a2',
        authorKind: 'Agent',
        authorId: 'jules',
        authorName: 'Jules',
        inReplyTo: 'q1',
        turnId: 'turn-2',
        text: 'Second draft',
        attempts: [
          makeAttempt({ messageId: 'a1', turnId: 'turn-1', text: 'First draft', superseded: true }),
          makeAttempt({ messageId: 'a2', turnId: 'turn-2', text: 'Second draft', superseded: false }),
        ],
      }),
    ]
    chat.parts = {
      'turn-1': [{ threadId: 't1', turnId: 'turn-1', seq: 1, at: '2026-12-29T12:00:05Z', part: { partId: 'p1', kind: 'file', kindVersion: 1, callId: null, summary: 'old.txt', data: {} } }],
      'turn-2': [{ threadId: 't1', turnId: 'turn-2', seq: 2, at: '2026-12-29T12:00:10Z', part: { partId: 'p2', kind: 'file', kindVersion: 1, callId: null, summary: 'new.txt', data: {} } }],
      'turn-keep': [{ threadId: 't1', turnId: 'turn-keep', seq: 3, at: '2026-12-29T12:00:15Z', part: { partId: 'p3', kind: 'file', kindVersion: 1, callId: null, summary: 'keep.txt', data: {} } }],
    }

    await chat.editAndResendMessage('q1', 'Updated prompt')

    expect(chat.messages).toHaveLength(1)
    expect(chat.messages[0]?.text).toBe('Updated prompt')
    expect(chat.selectedAttemptBySlot).toEqual({})
    expect(Object.keys(chat.parts)).toEqual(['turn-keep'])
    expect(chat.stoppedTurns).toEqual([{ turnId: 'turn-other', agent: 'alex', agentName: 'Alex' }])
  })

  it('store in-place regenerateTurn clears FailedTurn entry for the superseded turn', async () => {
    stubApi({
      'POST /api/threads/t1/turns/turn-fail/regenerate': {
        status: 202,
        body: { outcome: 'InPlace', threadId: 't1', turnId: 'turn-next', supersededMessageId: 'a-fail' },
      },
    })

    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.messages = [
      makeMsg({ messageId: 'q1', text: 'Prompt' }),
      makeMsg({ messageId: 'a-fail', authorKind: 'Agent', authorId: 'jules', authorName: 'Jules', inReplyTo: 'q1', turnId: 'turn-fail', text: 'Partial' }),
    ]
    chat.onTurnStarted({ turnId: 'turn-fail', threadId: 't1', agent: 'jules' })
    chat.onTurnFailed({ turnId: 'turn-fail', message: 'Timed out' })
    expect(chat.liveTimeline.some((i) => i.kind === 'failed' && i.turnId === 'turn-fail')).toBe(true)

    await chat.regenerateTurn('turn-fail')

    expect(chat.liveTimeline.some((i) => i.kind === 'failed' && i.turnId === 'turn-fail')).toBe(false)
    expect(chat.stashedAttemptsByTurn.has('turn-next')).toBe(true)
  })

  it('store openThread hydrates stoppedTurns and fallbackReplies from fetch response without breaking pagination and resets state', async () => {
    const rows: ChatMessage[] = Array.from({ length: 101 }, (_, i) =>
      makeMsg({ messageId: `m${i}`, text: `Msg ${i}`, version: i + 1 }),
    )
    rows[100] = {
      ...rows[100]!,
      stoppedTurns: [{ turnId: 'turn-stop-1', agent: 'jules', agentName: 'Jules' }],
      fallbackReplies: [
        makeMsg({
          messageId: 'a-fb',
          authorKind: 'Agent',
          authorId: 'jules',
          authorName: 'Jules',
          inReplyTo: 'm100',
          turnId: 'turn-fb',
          text: 'Earlier attempt text',
          superseded: true,
        }),
      ],
    }

    stubApi({
      'GET /api/threads/t2/messages': { status: 200, body: rows },
      'GET /api/rooms/r1/threads': { status: 200, body: [] },
      'GET /api/threads/t2/approvals': { status: 200, body: [] },
      'GET /api/threads/t2/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t2/mcp-elicitations': { status: 200, body: [] },
      'GET /api/threads/t2/egress-approvals': { status: 200, body: [] },
      'GET /api/threads/t2/turns/running': { status: 200, body: [] },
      'GET /api/threads/t2/files': { status: 200, body: [] },
      'GET /api/threads/t2/previews': { status: 200, body: [] },
      'GET /api/threads/t2/citations': { status: 200, body: [] },
      'GET /api/threads/t2/ui-parts': { status: 200, body: [] },
      'GET /api/threads/t2/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t2/activity': { status: 200, body: { threadId: 't2', subagentRuns: [], processes: [] } },
      'PUT /api/threads/t2/read': { status: 204 },
    })

    const chat = useChat()
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.stoppedTurns = [{ turnId: 'old', agent: 'old', agentName: 'Old' }]
    chat.selectedAttemptBySlot = { 'q1:jules': 'a1' }
    chat.regeneratingTurnIds = new Set(['old-regen'])
    chat.branchingMessageIds = new Set(['old-branch'])

    await chat.openThread('t2')

    expect(chat.selectedAttemptBySlot).toEqual({})
    expect(chat.regeneratingTurnIds.size).toBe(0)
    expect(chat.branchingMessageIds.size).toBe(0)
    expect(chat.hasOlderMessages).toBe(true)
    expect(chat.stoppedTurns).toEqual([{ turnId: 'turn-stop-1', agent: 'jules', agentName: 'Jules' }])
    // 100 paginated rows + 1 unpacked fallbackReply
    expect(chat.messages).toHaveLength(101)
    expect(chat.messages.at(-1)?.messageId).toBe('a-fb')
  })

  it('store filters hiddenAttemptTurnIds in both historicalTimeline and liveTimeline', () => {
    const chat = useChat()
    chat.currentThreadId = 't1'
    const attempts = [
      makeAttempt({ messageId: 'a1', turnId: 'turn-1', text: 'One', superseded: true }),
      makeAttempt({ messageId: 'a2', turnId: 'turn-2', text: 'Two', superseded: false }),
    ]
    chat.messages = [
      makeMsg({
        messageId: 'a2',
        authorKind: 'Agent',
        authorId: 'jules',
        authorName: 'Jules',
        inReplyTo: 'q1',
        turnId: 'turn-2',
        text: 'Two',
        attempts,
      }),
    ]
    chat.parts = {
      'turn-1': [{ threadId: 't1', turnId: 'turn-1', seq: 1, at: '2026-12-29T12:00:05Z', part: { partId: 'p1', kind: 'file', kindVersion: 1, callId: null, summary: 'old.txt', data: {} } }],
      'turn-2': [{ threadId: 't1', turnId: 'turn-2', seq: 2, at: '2026-12-29T12:00:10Z', part: { partId: 'p2', kind: 'file', kindVersion: 1, callId: null, summary: 'new.txt', data: {} } }],
    }

    // Active attempt is a2 (turn-2); turn-1 parts must be hidden.
    expect(chat.historicalTimeline.filter((i) => i.kind === 'files').map((i) => i.turnId)).toEqual(['turn-2'])
    expect(chat.liveTimeline.filter((i) => i.kind === 'files')).toHaveLength(0)

    // Switch to a1 (turn-1); turn-2 parts must be hidden.
    chat.setSelectedAttempt(attemptSlotKey(chat.messages[0]!), 'a1')
    expect(chat.historicalTimeline.filter((i) => i.kind === 'files').map((i) => i.turnId)).toEqual(['turn-1'])
  })

  it('ThreadContinuationBanner and ThreadList display branch lineage and pass focusMessageId', async () => {
    const parent = makeThread({ id: 't-parent', title: 'Original thread' })
    const branch = makeThread({
      id: 't-branch',
      title: 'Original thread (branch)',
      branchedFromThreadId: 't-parent',
      branchedFromTitle: 'Original thread',
      branchedFromMessageId: 'm42',
    })

    const banner = mount(ThreadContinuationBanner, {
      props: { thread: branch, roomArchived: false, threads: [parent, branch] },
    })
    const bannerEl = banner.get('[data-branched-from-banner]')
    expect(bannerEl.text()).toContain('Branched from')
    expect(bannerEl.get('button').text()).toBe('Original thread')
    await bannerEl.get('button').trigger('click')
    expect(banner.emitted('selectThread')).toEqual([['t-parent', 'm42']])

    const chat = useChat()
    chat.rooms = [{ id: 'r1', kind: 'Shared', name: 'General', people: ['p1'], agents: ['jules'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null }]
    chat.currentRoomId = 'r1'
    chat.threads = [parent, branch]
    const list = mount(ThreadList, { global: { plugins: [queryPlugin(seededQueryClient())] } })
    expect(list.findAll('[data-thread-branched-icon]')).toHaveLength(1)
  })

  it('StoppedTurnStrip renders stopped notice and emits regenerate', async () => {
    const w = mount(StoppedTurnStrip, {
      props: {
        stoppedTurns: [{ turnId: 'turn-s1', agent: 'jules', agentName: 'Jules' }],
        regeneratingTurnIds: new Set<string>(),
      },
    })
    expect(w.get('[data-stopped-turn-bar]').text()).toContain('Jules stopped.')
    await w.get('[data-regenerate-stopped-turn]').trigger('click')
    expect(w.emitted('regenerate')).toEqual([['turn-s1']])
  })

  it('Conversation updates Regenerating… via v-memo and auto-switches attempts for focusedMessageId', async () => {
    vi.useFakeTimers()
    const room = { id: 'r1', kind: 'Shared' as const, name: 'General', people: ['p1'], agents: ['jules'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null }
    const { release } = stubApiDeferred(
      {
        'GET /api/threads/t1/remembered': { status: 200, body: [] },
      },
      'POST /api/threads/t1/turns/turn-2/regenerate',
    )
    const chat = useChat()
    chat.rooms = [room]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.agents = [{ id: 'jules', displayName: 'Jules' }]
    chat.messages = [
      makeMsg({ messageId: 'q1', text: 'Explain branching' }),
      makeMsg({
        messageId: 'a2',
        authorKind: 'Agent',
        authorId: 'jules',
        authorName: 'Jules',
        inReplyTo: 'q1',
        turnId: 'turn-2',
        text: 'Second answer',
        attempts: [
          makeAttempt({ messageId: 'a1', turnId: 'turn-1', text: 'First answer', superseded: true }),
          makeAttempt({ messageId: 'a2', turnId: 'turn-2', text: 'Second answer', superseded: false }),
        ],
      }),
    ]

    const w = mount(Conversation, {
      global: { plugins: [queryPlugin(seededQueryClient())] },
      attachTo: document.body,
    })
    try {
      await flush()
      expect(w.get('[data-message-id="a2"]').text()).toContain('Second answer')

      // Focusing an earlier attempt auto-selects it and clears after 2s.
      chat.setFocusedMessageId('a1')
      await flush()
      expect(w.find('[data-message-id="a1"]').exists()).toBe(true)
      expect(w.get('[data-message-id="a1"]').text()).toContain('First answer')
      vi.advanceTimersByTime(2000)
      await flush()
      expect(chat.focusedMessageId).toBeNull()

      // Switch back to a2 and trigger in-place regenerate; v-memo must show Regenerating…
      chat.setSelectedAttempt(attemptSlotKey(chat.messages[1]!), 'a2')
      await flush()
      await w.get('[data-regenerate-message]').trigger('click')
      await flush()
      expect(w.get('[data-regenerate-message]').text()).toContain('Regenerating…')
      expect(w.get('[data-regenerate-message]').attributes('disabled')).toBeDefined()

      release({ status: 202, body: { outcome: 'InPlace', threadId: 't1', turnId: 'turn-3', supersededMessageId: 'a2' } })
      await flush()
      expect(chat.stashedAttemptsByTurn.has('turn-3')).toBe(true)
    } finally {
      w.unmount()
    }
  })

  it('Conversation updates branch chip title when child branch is renamed (H1)', async () => {
    stubApi({ 'GET /api/threads/t1/remembered': { status: 200, body: [] } })
    const chat = useChat()
    chat.rooms = [{ id: 'r1', kind: 'Shared', name: 'General', people: ['p1'], agents: ['jules'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null }]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [
      makeThread({
        id: 't1',
        title: 'Main chat',
        branches: [{ threadId: 't-branch', title: 'Old branch title', sourceMessageId: 'q1', at: '2026-12-29T12:05:00Z' }],
      }),
      makeThread({
        id: 't-branch',
        title: 'Old branch title',
        branchedFromThreadId: 't1',
        branchedFromMessageId: 'q1',
      }),
    ]
    chat.messages = [makeMsg({ messageId: 'q1', text: 'Source message' })]

    const w = mount(Conversation, {
      global: { plugins: [queryPlugin(seededQueryClient())] },
      attachTo: document.body,
    })
    try {
      await flush()
      expect(w.get('[data-message-branch-link]').text()).toBe('Old branch title')

      chat.setThreadTitle('t-branch', 'Renamed branch')
      await flush()
      expect(w.get('[data-message-branch-link]').text()).toBe('Renamed branch')
    } finally {
      w.unmount()
    }
  })

  it('openThread reload prunes resolved stashedAttemptsByTurn so attempt-1 parts reappear (H2)', async () => {
    const a1Attempt = makeAttempt({ messageId: 'a1', turnId: 'turn-1', text: 'First', superseded: true })
    const a2Attempt = makeAttempt({ messageId: 'a2', turnId: 'turn-2', text: 'Second', superseded: false })
    const a2Msg = makeMsg({
      messageId: 'a2',
      authorKind: 'Agent',
      authorId: 'jules',
      authorName: 'Jules',
      inReplyTo: 'q1',
      turnId: 'turn-2',
      text: 'Second',
      attempts: [a1Attempt, a2Attempt],
    })
    stubApi({
      'GET /api/threads/t1/messages': { status: 200, body: [makeMsg({ messageId: 'q1', text: 'Prompt' }), a2Msg] },
      'GET /api/rooms/r1/threads': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/vault-requests': { status: 200, body: [] },
      'GET /api/threads/t1/mcp-elicitations': { status: 200, body: [] },
      'GET /api/threads/t1/egress-approvals': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': { status: 200, body: [] },
      'GET /api/threads/t1/files': {
        status: 200,
        body: [
          { threadId: 't1', turnId: 'turn-1', seq: 1, at: '2026-12-29T12:00:05Z', part: { partId: 'p1', kind: 'file', kindVersion: 1, callId: null, summary: 'old.txt', data: {} } },
          { threadId: 't1', turnId: 'turn-2', seq: 2, at: '2026-12-29T12:00:10Z', part: { partId: 'p2', kind: 'file', kindVersion: 1, callId: null, summary: 'new.txt', data: {} } },
        ],
      },
      'GET /api/threads/t1/previews': { status: 200, body: [] },
      'GET /api/threads/t1/citations': { status: 200, body: [] },
      'GET /api/threads/t1/ui-parts': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/activity': { status: 200, body: { threadId: 't1', subagentRuns: [], processes: [] } },
      'PUT /api/threads/t1/read': { status: 204 },
    })

    const chat = useChat()
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.messages = [
      makeMsg({ messageId: 'q1', text: 'Prompt' }),
      makeMsg({ messageId: 'a1', authorKind: 'Agent', authorId: 'jules', authorName: 'Jules', inReplyTo: 'q1', turnId: 'turn-1', text: 'First' }),
    ]
    chat.onMessageSuperseded({ messageId: 'a1', threadId: 't1', kind: 'Regenerate', replacementTurnId: 'turn-2' })
    expect(chat.stashedAttemptsByTurn.has('turn-2')).toBe(true)

    await chat.openThread('t1', true)
    expect(chat.stashedAttemptsByTurn.size).toBe(0)

    chat.setSelectedAttempt(attemptSlotKey(a2Msg), 'a1')
    expect(chat.historicalTimeline.filter((i) => i.kind === 'files').map((i) => i.turnId)).toEqual(['turn-1'])
  })

  it('live stopTurn followed by onTurnCompleted populates stoppedTurns immediately without reload (H3)', async () => {
    stubApi({
      'POST /api/threads/t1/turns/turn-stop/stop': { status: 204 },
      'POST /api/threads/t1/turns/turn-fail-stop/stop': { status: 500 },
      'POST /api/threads/t1/turns/turn-regen-stop/stop': { status: 204 },
    })

    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.agents = [{ id: 'jules', displayName: 'Jules' }]
    chat.onTurnStarted({ turnId: 'turn-stop', threadId: 't1', agent: 'jules' })
    await chat.stopTurn('turn-stop')
    chat.onTurnCompleted({ turnId: 'turn-stop' })
    expect(chat.stoppedTurns).toEqual([{ turnId: 'turn-stop', agent: 'jules', agentName: 'Jules' }])

    // A failed stop call must not populate stoppedTurns.
    chat.stoppedTurns = []
    chat.onTurnStarted({ turnId: 'turn-fail-stop', threadId: 't1', agent: 'jules' })
    await expect(chat.stopTurn('turn-fail-stop')).rejects.toThrow()
    chat.onTurnCompleted({ turnId: 'turn-fail-stop' })
    expect(chat.stoppedTurns).toEqual([])

    // Stopping a regenerate turn that has a stashed prior attempt restores the stash without adding a stopped strip.
    chat.messages = [makeMsg({ messageId: 'a1', authorKind: 'Agent', authorId: 'jules', authorName: 'Jules', inReplyTo: 'q1', turnId: 'turn-prev', text: 'Prior' })]
    chat.onMessageSuperseded({ messageId: 'a1', threadId: 't1', kind: 'Regenerate', replacementTurnId: 'turn-regen-stop' })
    chat.onTurnStarted({ turnId: 'turn-regen-stop', threadId: 't1', agent: 'jules' })
    await chat.stopTurn('turn-regen-stop')
    chat.onTurnCompleted({ turnId: 'turn-regen-stop' })
    expect(chat.stoppedTurns).toEqual([])
    expect(chat.messages.find((m) => m.messageId === 'a1')?.superseded).toBe(true)
  })

  it('MessageReactionBar teleports mobile More sheet to document.body and emits branch on click', async () => {
    const origMatchMedia = window.matchMedia
    window.matchMedia = vi.fn().mockImplementation((query: string) => ({
      matches: query.includes('max-width: 639px'),
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    })) as unknown as typeof window.matchMedia

    const w = mount(MessageReactionBar, {
      props: { canBranch: true, canDelete: true },
      attachTo: document.body,
    })
    try {
      await w.get('[data-more-actions]').trigger('click')
      await flush()

      // Sheet must render under document.body (outside wrapper) so it clears the composer stacking context.
      expect(w.find('[role="menu"]').exists()).toBe(false)
      const teleportedMenu = document.body.querySelector('[role="menu"]')
      expect(teleportedMenu).not.toBeNull()

      const branchBtn = teleportedMenu!.querySelector<HTMLButtonElement>('[data-branch-message]')
      expect(branchBtn).not.toBeNull()
      branchBtn!.click()
      await flush()

      expect(w.emitted('branch')).toEqual([[]])
    } finally {
      w.unmount()
      window.matchMedia = origMatchMedia
    }
  })

  it('Conversation preserves focusedMessageId while loadingThread is true and scrolls target into view after load', async () => {
    vi.useFakeTimers()
    stubApi({ 'GET /api/threads/t1/remembered': { status: 200, body: [] } })
    const scrollIntoViewSpy = vi.fn()
    const origScrollIntoView = HTMLElement.prototype.scrollIntoView
    HTMLElement.prototype.scrollIntoView = scrollIntoViewSpy

    const chat = useChat()
    chat.rooms = [{ id: 'r1', kind: 'Shared', name: 'General', people: ['p1'], agents: ['jules'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null }]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.loadingThread = true
    chat.setFocusedMessageId('m-target')

    const w = mount(Conversation, {
      global: { plugins: [queryPlugin(seededQueryClient())] },
      attachTo: document.body,
    })
    try {
      const scrollerEl = w.get('.overflow-y-auto').element as HTMLElement
      Object.defineProperty(scrollerEl, 'scrollHeight', { value: 1800, configurable: true })
      Object.defineProperty(scrollerEl, 'clientHeight', { value: 400, configurable: true })
      const scrollToSpy = vi.fn()
      scrollerEl.scrollTo = scrollToSpy

      await flush()
      // Even after 2s while still loading, focusedMessageId must not expire.
      vi.advanceTimersByTime(2500)
      await flush()
      expect(chat.focusedMessageId).toBe('m-target')

      // Load completes with the target message present: must NOT snap to bottom, must scrollIntoView target.
      chat.messages = [
        makeMsg({ messageId: 'm-target', text: 'Parent source message' }),
        makeMsg({ messageId: 'm-later', text: 'Later message' }),
      ]
      chat.loadingThread = false
      await flush()
      await flush()

      expect(scrollToSpy).not.toHaveBeenCalled()
      expect(scrollIntoViewSpy).toHaveBeenCalledWith({ block: 'center', behavior: 'smooth' })

      vi.advanceTimersByTime(2000)
      await flush()
      expect(chat.focusedMessageId).toBeNull()
    } finally {
      w.unmount()
      HTMLElement.prototype.scrollIntoView = origScrollIntoView
    }
  })
})
