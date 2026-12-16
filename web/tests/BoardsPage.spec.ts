import type { QueryClient } from '@tanstack/vue-query'
import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/app/router'
import { useSession } from '@/features/auth/store'
import BoardsPage from '@/features/boards/pages/BoardsPage.vue'
import type { BoardDetail, BoardListResponse, BoardWorkflowSettings, WorkCard } from '@/features/boards/types'
import { queryClient } from '@/shared/query/client'
import { chooseOption, flush, optionsOf, queryPlugin, stubApi, type Route } from './helpers'

const defaultSettings: BoardWorkflowSettings = {
  autoDispatch: true,
  reviewerAgentId: null,
  coordinatorAgentId: null,
  workflowRoomId: null,
  maxConcurrentDispatches: 2,
  maxHandoffsPerCard: 6,
  denyAndCarryOn: false,
}

const hubHandlers = vi.hoisted(() => ({ current: {} as Record<string, (payload: unknown) => void> }))
vi.mock('@/shared/realtime/hub', async () => {
  const { hubInvalidations } = await import('@/shared/query/hubInvalidation')
  return {
    createHub: vi.fn((handlers: Record<string, (payload: unknown) => void>, _onReconnected?: () => void, options?: { queryClient?: QueryClient }) => {
      const merged = { ...handlers }
      if (options?.queryClient) {
        const inv = hubInvalidations(options.queryClient)
        for (const event of inv.events) {
          const prev = merged[event]
          merged[event] = (payload: unknown) => {
            prev?.(payload)
            inv.onEvent(event)
          }
        }
      }
      hubHandlers.current = merged
      return { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
    }),
  }
})

const boardId = '11111111-1111-1111-1111-111111111111'
const cardId = '22222222-2222-2222-2222-222222222222'

function sampleCard(overrides: Partial<WorkCard> = {}): WorkCard {
  return {
    id: cardId,
    boardId,
    number: 1,
    title: 'Implement Kanban board',
    description: 'Full stack board with audit trail',
    column: 'InProgress',
    position: 0,
    priority: 'High',
    labels: ['wave-3', 'backend'],
    acceptanceCriteria: [
      { id: '33333333-3333-3333-3333-333333333333', text: 'Unit tests pass', checked: true },
      { id: '44444444-4444-4444-4444-444444444444', text: 'QA verified', checked: false },
    ],
    assignee: { kind: 'Agent', id: 'coder', displayName: 'Coder' },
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
    createdAt: '2026-12-03T20:00:00Z',
    updatedAt: '2026-12-03T20:05:00Z',
    comments: [
      {
        id: '55555555-5555-5555-5555-555555555555',
        authorKind: 'Agent',
        authorId: 'jules',
        authorName: 'Jules',
        body: 'Assigned to Coder',
        createdAt: '2026-12-03T20:01:00Z',
      },
    ],
    auditTrail: [
      {
        id: '66666666-6666-6666-6666-666666666666',
        action: 'created',
        actorKind: 'Agent',
        actorId: 'jules',
        actorName: 'Jules',
        summary: 'Created #1 in InProgress',
        at: '2026-12-03T20:00:00Z',
      },
    ],
    ...overrides,
  }
}

type DynamicRoute = Route | (() => Route)

const mountedWrappers: Array<{ unmount: () => void }> = []

async function mountBoards(routes: Record<string, DynamicRoute>) {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Workshop' }

  const allRoutes: Record<string, DynamicRoute> = {
    'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
    'GET /api/me': { status: 200, body: session.me },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...routes,
  }
  const { fetchMock } = stubApi({})
  fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
    const entry = allRoutes[key]
    if (!entry) throw new Error(`unexpected fetch: ${key}`)
    const route = typeof entry === 'function' ? entry() : entry
    return new Response(route.body === undefined ? null : JSON.stringify(route.body), {
      status: route.status,
      headers: { 'Content-Type': 'application/json' },
    })
  })

  const router = createAppRouter(createMemoryHistory())
  await router.push('/boards')
  const wrapper = mount(BoardsPage, {
    global: {
      plugins: [pinia, router, queryPlugin(queryClient)],
      stubs: { AppSidebar: { template: '<div />' } },
    },
    attachTo: document.body,
  })
  mountedWrappers.push(wrapper)
  await flush()
  await flush()
  return { wrapper, router }
}

describe('BoardsPage', () => {
  afterEach(() => {
    while (mountedWrappers.length > 0) {
      mountedWrappers.pop()?.unmount()
    }
    queryClient.clear()
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('shows empty state when no boards exist', async () => {
    const empty: BoardListResponse = { boards: [], assignees: [], sharedRooms: [] }
    const { wrapper } = await mountBoards({
      'GET /api/boards': { status: 200, body: empty },
    })

    expect(wrapper.find('[data-boards-empty]').exists()).toBe(true)
    expect(wrapper.text()).toContain('No boards yet')
  })

  it('renders all six Kanban columns and places cards accurately', async () => {
    const list: BoardListResponse = {
      boards: [
        {
          id: boardId,
          name: 'Engineering',
          description: 'Main sprint board',
          scope: 'org:o1',
          roomId: null,
          columnCounts: { Backlog: 0, Ready: 0, InProgress: 1, InReview: 0, Blocked: 0, Done: 0 },
          totalCards: 1,
          settings: defaultSettings,
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        },
      ],
      assignees: [
        { kind: 'Agent', id: 'coder', displayName: 'Coder' },
        { kind: 'Person', id: 'p1', displayName: 'Jeff' },
      ],
      sharedRooms: [],
    }
    const detail: BoardDetail = {
      id: boardId,
      name: 'Engineering',
      description: 'Main sprint board',
      scope: 'org:o1',
      roomId: null,
      cards: [sampleCard()],
      assignees: list.assignees,
      createdAt: '2026-12-03T20:00:00Z',
      updatedAt: '2026-12-03T20:05:00Z',
    }

    const { wrapper } = await mountBoards({
      'GET /api/boards': { status: 200, body: list },
      [`GET /api/boards/${boardId}`]: { status: 200, body: detail },
    })

    for (const col of ['Backlog', 'Ready', 'InProgress', 'InReview', 'Blocked', 'Done']) {
      expect(wrapper.find(`[data-board-column="${col}"]`).exists()).toBe(true)
    }

    const inProgress = wrapper.get('[data-board-column="InProgress"]')
    expect(inProgress.text()).toContain('#1')
    expect(inProgress.text()).toContain('Implement Kanban board')
    expect(inProgress.text()).toContain('Coder')
    expect(inProgress.text()).toContain('1/2')
  })

  it('opens card details, posts a comment, and shows audit trail', async () => {
    const card = sampleCard()
    const updatedCard = sampleCard({
      comments: [
        ...card.comments,
        {
          id: '77777777-7777-7777-7777-777777777777',
          authorKind: 'Person',
          authorId: 'p1',
          authorName: 'Jeff',
          body: 'Looks solid!',
          createdAt: '2026-12-03T20:10:00Z',
        },
      ],
    })
    const list: BoardListResponse = {
      boards: [
        {
          id: boardId,
          name: 'Engineering',
          description: '',
          scope: 'org:o1',
          roomId: null,
          columnCounts: { Backlog: 0, Ready: 0, InProgress: 1, InReview: 0, Blocked: 0, Done: 0 },
          totalCards: 1,
          settings: defaultSettings,
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        },
      ],
      assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
      sharedRooms: [],
    }
    let currentCard = card

    const { wrapper } = await mountBoards({
      'GET /api/boards': { status: 200, body: list },
      [`GET /api/boards/${boardId}`]: () => ({
        status: 200,
        body: {
          id: boardId,
          name: 'Engineering',
          description: '',
          scope: 'org:o1',
          roomId: null,
          cards: [currentCard],
          assignees: list.assignees,
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        },
      }),
      [`POST /api/boards/${boardId}/cards/${cardId}/comments`]: () => {
        currentCard = updatedCard
        return { status: 200, body: updatedCard }
      },
    })

    await wrapper.get(`[data-card-id="${cardId}"]`).trigger('click')
    await flush()

    const commentInput = document.body.querySelector('[data-comment-input]') as HTMLTextAreaElement
    expect(commentInput).not.toBeNull()
    commentInput.value = 'Looks solid!'
    commentInput.dispatchEvent(new Event('input'))
    await flush()

    const commentForm = commentInput.closest('form')!
    commentForm.dispatchEvent(new Event('submit'))
    await flush()
    await flush()

    expect(document.body.textContent).toContain('Looks solid!')

    const auditTab = document.body.querySelector('[data-audit-tab]') as HTMLButtonElement
    auditTab.click()
    await flush()
    expect(document.body.querySelector('[data-audit-list]')?.textContent).toContain('Created #1 in InProgress')
  })

  it('refreshes board list and cards live when a boardChanged SignalR event arrives', async () => {
    let cards: WorkCard[] = [sampleCard()]
    const { wrapper } = await mountBoards({
      'GET /api/boards': () => ({
        status: 200,
        body: {
          boards: [
            {
              id: boardId,
              name: 'Engineering',
              description: '',
              scope: 'org:o1',
              roomId: null,
              columnCounts: { Backlog: 0, Ready: cards.length - 1, InProgress: 1, InReview: 0, Blocked: 0, Done: 0 },
              totalCards: cards.length,
              settings: defaultSettings,
              createdAt: '2026-12-03T20:00:00Z',
              updatedAt: '2026-12-03T20:05:00Z',
            },
          ],
          assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
          sharedRooms: [],
        },
      }),
      [`GET /api/boards/${boardId}`]: () => ({
        status: 200,
        body: {
          id: boardId,
          name: 'Engineering',
          description: '',
          scope: 'org:o1',
          roomId: null,
          cards,
          assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        },
      }),
    })

    expect(wrapper.text()).not.toContain('Agent created card')

    cards = [
      sampleCard(),
      sampleCard({
        id: '88888888-8888-8888-8888-888888888888',
        number: 2,
        title: 'Agent created card',
        column: 'Ready',
      }),
    ]

    hubHandlers.current.boardChanged?.({ boardId, cardId: '88888888-8888-8888-8888-888888888888', kind: 'card.created' })
    await flush()
    await flush()
    await flush()

    const ready = wrapper.get('[data-board-column="Ready"]')
    expect(ready.text()).toContain('#2')
    expect(ready.text()).toContain('Agent created card')
  })

  it('shows live dispatch status, open thread link, dispatch button, and saves board settings', async () => {
    let settings = { ...defaultSettings }
    let card = sampleCard({
      dispatchStatus: 'Queued',
      lastDispatchSummary: 'Queued for Coder',
      linkedRoomId: '99999999-9999-9999-9999-999999999999',
      linkedThreadId: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
    })

    const { wrapper } = await mountBoards({
      'GET /api/boards': () => ({
        status: 200,
        body: {
          boards: [
            {
              id: boardId,
              name: 'Engineering',
              description: '',
              scope: 'org:o1',
              roomId: null,
              columnCounts: { Backlog: 0, Ready: 0, InProgress: 1, InReview: 0, Blocked: 0, Done: 0 },
              totalCards: 1,
              settings,
              createdAt: '2026-12-03T20:00:00Z',
              updatedAt: '2026-12-03T20:05:00Z',
            },
          ],
          assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
          sharedRooms: [],
        },
      }),
      [`GET /api/boards/${boardId}`]: () => ({
        status: 200,
        body: {
          id: boardId,
          name: 'Engineering',
          description: '',
          scope: 'org:o1',
          roomId: null,
          cards: [card],
          assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        },
      }),
      [`POST /api/boards/${boardId}/cards/${cardId}/dispatch`]: () => {
        card = { ...card, dispatchStatus: 'Running', lastDispatchSummary: 'Running (Coder)' }
        return { status: 200, body: card }
      },
      [`PUT /api/boards/${boardId}/settings`]: () => {
        settings = { ...settings, autoDispatch: false, reviewerAgentId: 'coder' }
        return { status: 200, body: settings }
      },
      'GET /api/threads/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/previews': { status: 200, body: [] },
    })

    expect(wrapper.get('[data-dispatch-status="Queued"]').text()).toContain('Queued')
    expect(wrapper.get('[data-auto-dispatch-pill]').text()).toContain('Auto-dispatch: On')

    await wrapper.get(`[data-card-id="${cardId}"]`).trigger('click')
    await flush()

    const threadLink = document.body.querySelector('[data-open-card-thread]') as HTMLAnchorElement
    expect(threadLink).not.toBeNull()
    expect(threadLink.getAttribute('href')).toContain('/rooms/99999999-9999-9999-9999-999999999999/threads/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa')

    const dispatchBtn = document.body.querySelector('[data-dispatch-card]') as HTMLButtonElement
    dispatchBtn.click()
    await flush()
    await flush()
    expect(document.body.querySelector('[data-detail-dispatch-status]')?.textContent).toContain('Running')

    // Close card detail dialog and open board settings dialog
    const closeBtn = Array.from(document.body.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'Close')
    closeBtn?.click()
    await flush()

    await wrapper.get('[data-board-settings-button]').trigger('click')
    await flush()

    const toggle = document.body.querySelector('[data-auto-dispatch-toggle]') as HTMLButtonElement
    expect(toggle.getAttribute('aria-checked')).toBe('true')
    toggle.click()
    await flush()
    expect(toggle.getAttribute('aria-checked')).toBe('false')

    const saveBtn = document.body.querySelector('[data-save-board-settings]') as HTMLButtonElement
    saveBtn.closest('form')!.dispatchEvent(new Event('submit'))
    await flush()
    await flush()

    expect(wrapper.get('[data-auto-dispatch-pill]').text()).toContain('Auto-dispatch: Off')
  })

  it('renders WaitingSubagents badge, preview pills, notify checkbox, and workflow room selector', async () => {
    const sharedRoomId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
    const card = sampleCard({
      dispatchStatus: 'WaitingSubagents',
      lastDispatchSummary: 'Waiting on 1 subagent(s)...',
      linkedRoomId: sharedRoomId,
      linkedThreadId: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
      workspaceKey: `r-${sharedRoomId.replaceAll('-', '')}-coder`,
    })

    const { wrapper } = await mountBoards({
      'GET /api/boards': {
        status: 200,
        body: {
          boards: [
            {
              id: boardId,
              name: 'Engineering',
              description: '',
              scope: 'org:o1',
              roomId: null,
              columnCounts: { Backlog: 0, Ready: 0, InProgress: 1, InReview: 0, Blocked: 0, Done: 0 },
              totalCards: 1,
              settings: defaultSettings,
              createdAt: '2026-12-03T20:00:00Z',
              updatedAt: '2026-12-03T20:05:00Z',
            },
          ],
          assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
          sharedRooms: [{ id: sharedRoomId, name: 'Bill/Scout' }],
        },
      },
      [`GET /api/boards/${boardId}`]: {
        status: 200,
        body: {
          id: boardId,
          name: 'Engineering',
          description: '',
          scope: 'org:o1',
          roomId: null,
          cards: [card],
          assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        },
      },
      'GET /api/threads/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/previews': {
        status: 200,
        body: [
          {
            threadId: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
            turnId: 't1',
            seq: 1,
            at: '2026-12-04T12:00:00Z',
            part: {
              partId: 'pv1',
              kind: 'preview',
              kindVersion: 1,
              callId: 'c1',
              summary: 'TODO app',
              data: { agent: 'coder', port: 5080, path: '/', title: 'TODO App' },
            },
          },
        ],
      },
    })

    expect(wrapper.get('[data-dispatch-status="WaitingSubagents"]').text()).toContain('Subagents')

    await wrapper.get(`[data-card-id="${cardId}"]`).trigger('click')
    await flush()
    await flush()

    expect(document.body.querySelector('[data-card-preview-button]')?.textContent).toContain('TODO App :5080')
    const notifyCheckbox = document.body.querySelector('[data-comment-notify]') as HTMLButtonElement
    expect(notifyCheckbox).not.toBeNull()
    expect(notifyCheckbox.getAttribute('aria-checked')).toBe('true')

    const closeBtn = Array.from(document.body.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'Close')
    closeBtn?.click()
    await flush()

    await wrapper.get('[data-board-settings-button]').trigger('click')
    await flush()

    const wfSelect = document.body.querySelector('[data-workflow-room-select]') as HTMLButtonElement
    expect(wfSelect).not.toBeNull()
    const wfOptions = await optionsOf(wfSelect)
    expect(wfOptions.map((o) => o.label)).toContain('Room: Bill/Scout')
  })

  it('preserves comment draft, new criterion draft, and dirty title when card refreshes on poll or SignalR', async () => {
    const initialCard = sampleCard({
      id: cardId,
      title: 'Original title',
      description: 'Original description',
      dispatchStatus: 'Queued',
      auditTrail: [{ id: 'a1', action: 'created', at: '2026-12-04T12:00:00Z', actorKind: 'Person', actorId: 'p1', actorName: 'Jeff', summary: 'Created card' }],
    })
    const refreshedCard = sampleCard({
      id: cardId,
      title: 'Original title',
      description: 'Updated description from server',
      dispatchStatus: 'Running',
      auditTrail: [
        { id: 'a1', action: 'created', at: '2026-12-04T12:00:00Z', actorKind: 'Person', actorId: 'p1', actorName: 'Jeff', summary: 'Created card' },
        { id: 'a2', action: 'dispatched', at: '2026-12-04T12:01:00Z', actorKind: 'Agent', actorId: 'coder', actorName: 'Coder', summary: 'Started work' },
      ],
    })

    const list: BoardListResponse = {
      boards: [{
        id: boardId,
        name: 'Engineering',
        description: 'Main sprint board',
        scope: 'org:o1',
        roomId: null,
        columnCounts: { Backlog: 0, Ready: 0, InProgress: 1, InReview: 0, Blocked: 0, Done: 0 },
        totalCards: 1,
        settings: defaultSettings,
        createdAt: '2026-12-03T20:00:00Z',
        updatedAt: '2026-12-03T20:05:00Z',
      }],
      assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
      sharedRooms: [],
    }
    let currentCard = initialCard
    const { wrapper } = await mountBoards({
      'GET /api/boards': { status: 200, body: list },
      [`GET /api/boards/${boardId}`]: () => ({
        status: 200,
        body: {
          id: boardId,
          name: 'Engineering',
          description: 'Main sprint board',
          scope: 'org:o1',
          roomId: null,
          cards: [currentCard],
          assignees: list.assignees,
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        } satisfies BoardDetail,
      }),
    })

    await wrapper.get(`[data-card-id="${cardId}"]`).trigger('click')
    await flush()

    const commentInput = document.body.querySelector('[data-comment-input]') as HTMLTextAreaElement
    commentInput.value = 'Draft review note'
    commentInput.dispatchEvent(new Event('input'))

    const criterionInput = document.body.querySelector('input[placeholder="Add acceptance criterion..."]') as HTMLInputElement
    criterionInput.value = 'Draft criterion'
    criterionInput.dispatchEvent(new Event('input'))

    const titleInput = document.body.querySelector('#detail-title') as HTMLInputElement
    titleInput.value = 'Locally edited title'
    titleInput.dispatchEvent(new Event('input'))
    await flush()

    currentCard = refreshedCard
    hubHandlers.current.boardChanged?.({ boardId })
    for (let i = 0; i < 4; i++) await flush()

    expect((document.body.querySelector('[data-comment-input]') as HTMLTextAreaElement).value).toBe('Draft review note')
    expect((document.body.querySelector('input[placeholder="Add acceptance criterion..."]') as HTMLInputElement).value).toBe('Draft criterion')
    expect((document.body.querySelector('#detail-title') as HTMLInputElement).value).toBe('Locally edited title')
    expect((document.body.querySelector('#detail-desc') as HTMLTextAreaElement).value).toBe('Updated description from server')
    expect(document.body.querySelector('[data-detail-dispatch-status]')?.textContent).toContain('Running')
  })

  it('requires confirmation before deleting a card or archiving a board', async () => {
    const initialCard = sampleCard({ id: cardId, title: 'Disposable card' })
    const list: BoardListResponse = {
      boards: [{
        id: boardId,
        name: 'Engineering',
        description: 'Main sprint board',
        scope: 'org:o1',
        roomId: null,
        columnCounts: { Backlog: 0, Ready: 0, InProgress: 1, InReview: 0, Blocked: 0, Done: 0 },
        totalCards: 1,
        settings: defaultSettings,
        createdAt: '2026-12-03T20:00:00Z',
        updatedAt: '2026-12-03T20:05:00Z',
      }],
      assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
      sharedRooms: [],
    }
    let deleteCardCalled = false
    let archiveBoardCalled = false
    const { wrapper } = await mountBoards({
      'GET /api/boards': { status: 200, body: list },
      [`GET /api/boards/${boardId}`]: {
        status: 200,
        body: {
          id: boardId,
          name: 'Engineering',
          description: 'Main sprint board',
          scope: 'org:o1',
          roomId: null,
          cards: [initialCard],
          assignees: list.assignees,
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        } satisfies BoardDetail,
      },
      [`DELETE /api/boards/${boardId}/cards/${cardId}`]: () => {
        deleteCardCalled = true
        return { status: 204 }
      },
      [`DELETE /api/boards/${boardId}`]: () => {
        archiveBoardCalled = true
        return { status: 204 }
      },
    })

    await wrapper.get(`[data-card-id="${cardId}"]`).trigger('click')
    await flush()

    const deleteCardBtn = document.body.querySelector('[data-delete-card]') as HTMLButtonElement
    deleteCardBtn.click()
    await flush()
    expect(deleteCardCalled).toBe(false)
    expect(document.body.querySelector('#detail-title')).not.toBeNull()

    const confirmDeleteCardBtn = document.body.querySelector('[data-testid="confirm-delete-card"]') as HTMLButtonElement
    expect(confirmDeleteCardBtn).toBeTruthy()
    confirmDeleteCardBtn.click()
    for (let i = 0; i < 4; i++) await flush()
    expect(deleteCardCalled).toBe(true)

    await wrapper.get('[data-archive-board]').trigger('click')
    await flush()
    expect(archiveBoardCalled).toBe(false)

    const confirmArchiveBtn = document.body.querySelector('[data-testid="confirm-archive-board"]') as HTMLButtonElement
    expect(confirmArchiveBtn).toBeTruthy()
    confirmArchiveBtn.click()
    for (let i = 0; i < 4; i++) await flush()
    expect(archiveBoardCalled).toBe(true)
  })

  it('keeps remote label and criterion updates after local save and snaps back rejected column move', async () => {
    let currentCard = sampleCard({
      labels: ['alpha'],
      acceptanceCriteria: [{ id: 'c1', text: 'Existing check', checked: false }],
    })
    const list: BoardListResponse = {
      boards: [{
        id: boardId,
        name: 'Engineering',
        description: 'Main sprint board',
        scope: 'org:o1',
        roomId: null,
        columnCounts: { Backlog: 0, Ready: 0, InProgress: 1, InReview: 0, Blocked: 0, Done: 0 },
        totalCards: 1,
        settings: defaultSettings,
        createdAt: '2026-12-03T20:00:00Z',
        updatedAt: '2026-12-03T20:05:00Z',
      }],
      assignees: [{ kind: 'Agent', id: 'coder', displayName: 'Coder' }],
      sharedRooms: [],
    }

    const { wrapper } = await mountBoards({
      'GET /api/boards': { status: 200, body: list },
      [`GET /api/boards/${boardId}`]: () => ({
        status: 200,
        body: {
          id: boardId,
          name: 'Engineering',
          description: 'Main sprint board',
          scope: 'org:o1',
          roomId: null,
          cards: [currentCard],
          assignees: list.assignees,
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        } satisfies BoardDetail,
      }),
      [`PUT /api/boards/${boardId}/cards/${cardId}`]: () => {
        currentCard = sampleCard({
          labels: ['a', 'b'],
          acceptanceCriteria: [
            { id: 'c1', text: 'Existing check', checked: false },
            { id: 'c2', text: 'New check', checked: false },
          ],
        })
        return { status: 200, body: currentCard }
      },
      [`POST /api/boards/${boardId}/cards/${cardId}/move`]: {
        status: 400,
        body: { title: 'Cannot move card' },
      },
    })

    await wrapper.get(`[data-card-id="${cardId}"]`).trigger('click')
    await flush()

    // Save unspaced labels `a,b` and add a new criterion without id
    const labelsInput = document.body.querySelector('#detail-labels') as HTMLInputElement
    labelsInput.value = 'a,b'
    labelsInput.dispatchEvent(new Event('input'))

    const criterionInput = document.body.querySelector('input[placeholder="Add acceptance criterion..."]') as HTMLInputElement
    criterionInput.value = 'New check'
    criterionInput.dispatchEvent(new Event('input'))
    await flush()
    const addCriterionBtn = criterionInput.closest('form')!.querySelector('button[type="submit"]') as HTMLButtonElement
    addCriterionBtn.click()
    for (let i = 0; i < 4; i++) await flush()

    expect((document.body.querySelector('#detail-labels') as HTMLInputElement).value).toBe('a, b')

    // Remote agent updates labels and checks off `New check`
    currentCard = sampleCard({
      labels: ['a', 'b', 'remote-tag'],
      acceptanceCriteria: [
        { id: 'c1', text: 'Existing check', checked: false },
        { id: 'c2', text: 'New check', checked: true },
      ],
    })
    hubHandlers.current.boardChanged?.({ boardId })
    for (let i = 0; i < 4; i++) await flush()

    expect((document.body.querySelector('#detail-labels') as HTMLInputElement).value).toBe('a, b, remote-tag')
    const checkboxes = Array.from(document.body.querySelectorAll('[data-criterion-checkbox]')) as HTMLButtonElement[]
    expect(checkboxes[1]?.getAttribute('aria-checked')).toBe('true')

    // Rejected column move snaps back to server's column ('InProgress')
    const colSelect = document.body.querySelector('[data-detail-column]') as HTMLButtonElement
    await chooseOption(colSelect, 'Done')
    for (let i = 0; i < 4; i++) await flush()

    expect(colSelect.textContent).toContain('In Progress')
  })

  it('supports touch move sheet for intra-column reorder and cross-column move to Blocked with reason', async () => {
    const cardA = sampleCard({ id: 'aaaaaaaa-0000-0000-0000-000000000001', number: 1, title: 'First card', column: 'Ready', position: 0 })
    const cardB = sampleCard({ id: 'bbbbbbbb-0000-0000-0000-000000000002', number: 2, title: 'Second card', column: 'Ready', position: 1 })
    const moveRequests: Array<{ cardId: string; body: Record<string, unknown> }> = []
    let cards = [cardA, cardB]

    const { wrapper } = await mountBoards({
      'GET /api/boards': {
        status: 200,
        body: {
          boards: [{
            id: boardId,
            name: 'Engineering',
            description: 'Main sprint board',
            scope: 'org:o1',
            roomId: null,
            columnCounts: { Backlog: 0, Ready: 2, InProgress: 0, InReview: 0, Blocked: 0, Done: 0 },
            totalCards: 2,
            settings: defaultSettings,
            createdAt: '2026-12-03T20:00:00Z',
            updatedAt: '2026-12-03T20:05:00Z',
          }],
          assignees: [{ kind: 'Person', id: 'p1', displayName: 'Jeff' }],
          sharedRooms: [],
        } satisfies BoardListResponse,
      },
      [`GET /api/boards/${boardId}`]: () => ({
        status: 200,
        body: {
          id: boardId,
          name: 'Engineering',
          description: 'Main sprint board',
          scope: 'org:o1',
          roomId: null,
          cards,
          assignees: [{ kind: 'Person', id: 'p1', displayName: 'Jeff' }],
          createdAt: '2026-12-03T20:00:00Z',
          updatedAt: '2026-12-03T20:05:00Z',
        } satisfies BoardDetail,
      }),
      [`POST /api/boards/${boardId}/cards/${cardB.id}/move`]: () => {
        moveRequests.push({ cardId: cardB.id, body: { column: 'Ready', position: 0 } })
        cards = [{ ...cardB, position: 0 }, { ...cardA, position: 1 }]
        return { status: 200, body: { ...cardB, position: 0 } }
      },
      [`POST /api/boards/${boardId}/cards/${cardA.id}/move`]: () => {
        moveRequests.push({ cardId: cardA.id, body: { column: 'Blocked', reason: 'Waiting on API' } })
        cards = [{ ...cardB, position: 0 }, { ...cardA, column: 'Blocked', position: 0, blockedReason: 'Waiting on API' }]
        return { status: 200, body: { ...cardA, column: 'Blocked', position: 0, blockedReason: 'Waiting on API' } }
      },
    })

    // Mobile column jumper pills exist
    expect(wrapper.find('[data-mobile-column-nav]').exists()).toBe(true)

    // Click Move on cardB (index 1) -> does NOT open card detail modal, opens touch Move sheet
    await wrapper.get(`[data-card-move-trigger="${cardB.id}"]`).trigger('click')
    await flush()
    expect(document.body.querySelector('#detail-title')).toBeNull()
    expect(document.body.querySelector('[data-card-move-menu]')).not.toBeNull()

    const moveUpBtn = document.body.querySelector('[data-move-up]') as HTMLButtonElement
    expect(moveUpBtn.disabled).toBe(false)
    moveUpBtn.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(moveRequests).toHaveLength(1)
    expect(moveRequests[0]!.cardId).toBe(cardB.id)

    // Move cardA to Blocked with a blocker reason
    await wrapper.get(`[data-card-move-trigger="${cardA.id}"]`).trigger('click')
    await flush()
    const toBlocked = document.body.querySelector('[data-move-to-column="Blocked"]') as HTMLButtonElement
    toBlocked.click()
    await flush()

    const reasonInput = document.body.querySelector('[data-move-blocked-reason]') as HTMLInputElement
    expect(reasonInput).not.toBeNull()
    reasonInput.value = 'Waiting on API'
    reasonInput.dispatchEvent(new Event('input'))
    await flush()
    const confirmBlocked = document.body.querySelector('[data-confirm-move-blocked]') as HTMLButtonElement
    confirmBlocked.closest('form')!.dispatchEvent(new Event('submit'))
    for (let i = 0; i < 4; i++) await flush()

    expect(moveRequests).toHaveLength(2)
    expect(wrapper.get('[data-board-column="Blocked"]').text()).toContain('Waiting on API')
  })
})
