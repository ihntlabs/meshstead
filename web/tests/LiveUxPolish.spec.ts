import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/app/router'
import { useSession } from '@/features/auth/store'
import BoardsPage from '@/features/boards/pages/BoardsPage.vue'
import type { BoardDetail, BoardListResponse } from '@/features/boards/types'
import BackgroundProcessPill from '@/features/chat/components/BackgroundProcessPill.vue'
import Conversation from '@/features/chat/components/Conversation.vue'
import SubagentRunCard from '@/features/chat/components/SubagentRunCard.vue'
import { useChat } from '@/features/chat/store'
import type { BackgroundProcessActivity, SubagentRunActivity, ThreadActivity } from '@/features/chat/types'
import { queryClient } from '@/shared/query/client'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

const connection = vi.hoisted(() => ({
  current: null as ReturnType<typeof import('./helpers').fakeHubConnection> | null,
  built: 0,
}))

vi.mock('@microsoft/signalr', async (original) => {
  const real = await original<typeof import('@microsoft/signalr')>()
  const { fakeHubConnection } = await import('./helpers')
  class FakeBuilder {
    withUrl() { return this }
    withAutomaticReconnect() { return this }
    configureLogging() { return this }
    build() {
      connection.built++
      return (connection.current ??= fakeHubConnection()) as never
    }
  }
  return { ...real, HubConnectionBuilder: FakeBuilder }
})

Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

const boardId = '11111111-1111-1111-1111-111111111111'
const mounted: Array<{ unmount: () => void }> = []

async function settle() {
  for (let i = 0; i < 4; i++) await flush()
}

function sampleRun(overrides: Partial<SubagentRunActivity> = {}): SubagentRunActivity {
  return {
    id: 'run-1',
    parentTurnId: 'turn-1',
    parentSubagentRunId: null,
    parentAgentId: 'jules',
    parentAgentName: 'Jules',
    targetAgentId: 'coder',
    targetAgentName: 'Coder',
    status: 'Running',
    depth: 1,
    maxDepth: 3,
    step: 2,
    maxSteps: 6,
    taskSummary: 'Audit authentication middleware and report gaps.',
    allowedTools: ['read_file', 'search_files'],
    resultSummary: null,
    failureReason: null,
    inputTokens: 320,
    outputTokens: 90,
    cachedInputTokens: 0,
    createdAt: '2026-12-04T10:00:00Z',
    startedAt: '2026-12-04T10:00:02Z',
    completedAt: null,
    steps: [
      {
        step: 1,
        at: '2026-12-04T10:00:05Z',
        calls: [
          { callId: 'c1', tool: 'search_files', outcome: 'Succeeded', withheld: false, spawnedChildRunId: null },
          { callId: 'c2', tool: 'list_read', outcome: 'Succeeded', withheld: true, spawnedChildRunId: null },
        ],
      },
    ],
    ...overrides,
  }
}

function sampleProcess(overrides: Partial<BackgroundProcessActivity> = {}): BackgroundProcessActivity {
  return {
    processId: 'p-0123456789ab',
    name: 'vite-dev',
    commandSummary: 'pnpm --dir web dev --port 5173',
    agentId: 'coder',
    agentName: 'Coder',
    status: 'watching',
    exitCode: null,
    pollCount: 2,
    startedAt: '2026-12-04T10:01:00Z',
    completedAt: null,
    ...overrides,
  }
}

describe('Wave 4 Live UX Polish', () => {
  beforeEach(() => {
    connection.current = null
    connection.built = 0
  })

  afterEach(() => {
    while (mounted.length > 0) mounted.pop()?.unmount()
    vi.unstubAllGlobals()
    queryClient.clear()
    document.body.innerHTML = ''
  })

  it('SubagentRunCard is collapsible and displays step/tool/result details when expanded', async () => {
    const wrapper = mount(SubagentRunCard, {
      props: {
        run: sampleRun({
          status: 'Completed',
          resultSummary: 'Verified auth middleware covers all routes.',
          completedAt: '2026-12-04T10:00:25Z',
        }),
      },
    })
    mounted.push(wrapper)

    const toggle = wrapper.get('[data-subagent-toggle]')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.find('[data-subagent-details]').exists()).toBe(false)
    expect(wrapper.text()).toContain('Coder')
    expect(wrapper.text()).toContain('Completed')
    expect(wrapper.text()).toContain('step 2/6')

    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    const details = wrapper.get('[data-subagent-details]')
    expect(details.text()).toContain('Delegated by Jules')
    expect(details.text()).toContain('read_file')
    expect(details.text()).toContain('search_files')
    expect(details.text()).toContain('(withheld)')
    expect(details.text()).toContain('410 tokens')
    expect(details.text()).toContain('Verified auth middleware covers all routes.')
  })

  it('BackgroundProcessPill is collapsible and displays command and exit status when expanded', async () => {
    const wrapper = mount(BackgroundProcessPill, {
      props: {
        process: sampleProcess({
          status: 'completed',
          exitCode: 0,
          completedAt: '2026-12-04T10:02:00Z',
        }),
      },
    })
    mounted.push(wrapper)

    const toggle = wrapper.get('[data-process-toggle]')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.find('[data-process-details]').exists()).toBe(false)
    expect(wrapper.text()).toContain('vite-dev')
    expect(wrapper.text()).toContain('Exit 0')

    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    const details = wrapper.get('[data-process-details]')
    expect(details.text()).toContain('p-0123456789ab')
    expect(details.text()).toContain('pnpm --dir web dev --port 5173')
    expect(details.text()).toContain('Coder')
  })

  it('Conversation loads thread activity on open and live-refreshes when threadActivityChanged arrives', async () => {
    let activity: ThreadActivity = {
      threadId: 't1',
      subagentRuns: [sampleRun({ status: 'Running', step: 1, maxSteps: 4 })],
      processes: [sampleProcess({ status: 'watching' })],
    }

    const routes: Record<string, Route> = {
      'GET /api/rooms': { status: 200, body: [{ id: 'r1', kind: 'Shared', name: 'Eng', agents: ['jules', 'coder'], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null }] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }, { id: 'coder', displayName: 'Coder' }] },
      'GET /api/rooms/r1/threads': { status: 200, body: [{ id: 't1', title: 'Live Activity', startedAt: '2026-12-04T10:00:00Z', listening: [], canDelete: true }] },
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [] },
      'GET /api/threads/t1/previews': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/preview/config': { status: 200, body: { enabled: false, wildcard: false } },
    }
    const stub = stubApi(routes)
    stub.fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
      stub.calls.push(key)
      if (key === 'GET /api/threads/t1/activity') {
        return new Response(JSON.stringify(activity), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      const route = routes[key]
      if (!route) throw new Error(`unexpected fetch: ${key}`)
      return new Response(JSON.stringify(route.body ?? null), { status: route.status, headers: { 'Content-Type': 'application/json' } })
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    useSession(pinia).me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Workshop' }

    const chat = useChat()
    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)

    await chat.loadDirectory()
    await chat.openRoom('r1')
    await chat.openThread('t1')
    await settle()

    expect(wrapper.find('[data-thread-activity]').exists()).toBe(true)
    expect(wrapper.get('[data-subagent-card]').text()).toContain('Running')
    expect(wrapper.get('[data-process-pill]').text()).toContain('Running')

    activity = {
      threadId: 't1',
      subagentRuns: [sampleRun({ status: 'Completed', step: 2, maxSteps: 4, resultSummary: 'Done checking auth.' })],
      processes: [sampleProcess({ status: 'completed', exitCode: 0 })],
    }

    connection.current!.push('threadActivityChanged', { threadId: 't1' })
    await settle()

    expect(wrapper.get('[data-subagent-card]').text()).toContain('Completed')
    expect(wrapper.get('[data-process-pill]').text()).toContain('Exit 0')
  })

  it('BoardsPage uses real createHub SignalR wiring to invalidate TanStack Query on boardChanged', async () => {
    let totalCards = 0
    let cards: BoardDetail['cards'] = []
    const routes: Record<string, Route> = {
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Workshop' } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    }
    const stub = stubApi(routes)
    stub.fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
      stub.calls.push(key)
      if (key === 'GET /api/boards') {
        const body: BoardListResponse = {
          boards: [{
            id: boardId,
            name: 'Live Board',
            description: '',
            scope: 'org:o1',
            roomId: null,
            columnCounts: { Backlog: totalCards, Ready: 0, InProgress: 0, InReview: 0, Blocked: 0, Done: 0 },
            totalCards,
            settings: {
              autoDispatch: true,
              reviewerAgentId: null,
              coordinatorAgentId: null,
              workflowRoomId: null,
              maxConcurrentDispatches: 2,
              maxHandoffsPerCard: 6,
              denyAndCarryOn: false,
            },
            createdAt: '2026-12-04T10:00:00Z',
            updatedAt: '2026-12-04T10:00:00Z',
          }],
          assignees: [],
          sharedRooms: [],
        }
        return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (key === `GET /api/boards/${boardId}`) {
        const body: BoardDetail = {
          id: boardId,
          name: 'Live Board',
          description: '',
          scope: 'org:o1',
          roomId: null,
          cards,
          assignees: [],
          createdAt: '2026-12-04T10:00:00Z',
          updatedAt: '2026-12-04T10:00:00Z',
        }
        return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      const route = routes[key]
      if (!route) throw new Error(`unexpected fetch: ${key}`)
      return new Response(JSON.stringify(route.body ?? null), { status: route.status, headers: { 'Content-Type': 'application/json' } })
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    useSession(pinia).me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Workshop' }

    const router = createAppRouter(createMemoryHistory())
    await router.push('/boards')
    const wrapper = mount(BoardsPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AppSidebar: { template: '<div />' } },
      },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await settle()

    expect(connection.current?.start).toHaveBeenCalled()
    expect(connection.current?.invoke).not.toHaveBeenCalled()
    expect(wrapper.text()).not.toContain('SignalR pushed card')

    totalCards = 1
    cards = [{
      id: 'c-live',
      boardId,
      number: 7,
      title: 'SignalR pushed card',
      description: '',
      column: 'Backlog',
      position: 0,
      priority: 'Urgent',
      labels: [],
      acceptanceCriteria: [],
      assignee: null,
      blockedReason: null,
      linkedRoomId: null,
      linkedThreadId: null,
      dispatchStatus: 'Idle',
      activeDispatchTurnId: null,
      lastDispatchSummary: null,
      dispatchedAt: null,
      createdByKind: 'Agent',
      createdById: 'jules',
      createdByName: 'Jules',
      createdAt: '2026-12-04T10:05:00Z',
      updatedAt: '2026-12-04T10:05:00Z',
      comments: [],
      auditTrail: [],
    }]

    connection.current!.push('boardChanged', { boardId, cardId: 'c-live', kind: 'card.created' })
    await settle()

    const backlog = wrapper.get('[data-board-column="Backlog"]')
    expect(backlog.text()).toContain('#7')
    expect(backlog.text()).toContain('SignalR pushed card')
  })
})
