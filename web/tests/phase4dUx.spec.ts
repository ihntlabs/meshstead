import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import RoomsAdminPage from '@/features/admin/pages/RoomsAdminPage.vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import NewRoomDialog from '@/features/chat/components/NewRoomDialog.vue'
import ShareExcerptDialog from '@/features/chat/components/ShareExcerptDialog.vue'
import { useChat } from '@/features/chat/store'
import type { ChatMessage } from '@/features/chat/types'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []

afterEach(() => {
  while (mounted.length) mounted.pop()!.unmount()
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
})

function setupPiniaAndRouter() {
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  return { pinia, router }
}

const msg = (text = 'Draft summary'): ChatMessage => ({
  messageId: 'm1',
  threadId: 't1',
  authorKind: 'Agent',
  authorId: 'a1',
  authorName: 'Jules',
  text,
  at: '2030-11-27T12:00:00Z',
  turnId: null,
})

describe('Phase 4d multi-room & excerpt sharing UX', () => {
  it('NewRoomDialog creates an Everyone-in-org shared room and omits manual people', async () => {
    const { fetchMock } = stubApi({
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'POST /api/rooms': { status: 200, body: { roomId: 'room-open' } },
    } satisfies Record<string, Route>)

    const { pinia, router } = setupPiniaAndRouter()
    const chat = useChat()
    chat.people = [
      { id: 'p1', displayName: 'Alice', role: 'Admin' },
      { id: 'p2', displayName: 'Bob', role: 'Member' },
    ]
    chat.agents = [{ id: 'a1', displayName: 'Jules' }]

    const wrapper = mount(NewRoomDialog, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()

    const dialog = document.querySelector('[role="dialog"]')!
    const input = dialog.querySelector('input[type="text"]') as HTMLInputElement
    input.value = 'Town Square'
    input.dispatchEvent(new Event('input'))

    const checkboxes = [...dialog.querySelectorAll('[role="checkbox"]')] as HTMLButtonElement[]
    // First checkbox is "Everyone in org"; clicking it hides the individual People list.
    checkboxes[0]!.click()
    await flush()
    expect(dialog.textContent).not.toContain('Bob')

    const submit = [...dialog.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Create room')!
    submit.click()
    for (let i = 0; i < 4; i++) await flush()

    const post = fetchMock.mock.calls.find(([url, init]) => String(url).endsWith('/api/rooms') && (init?.method ?? 'GET') === 'POST')
    expect(post).toBeDefined()
    expect(JSON.parse(post![1]!.body as string)).toEqual({ name: 'Town Square', people: [], agents: [], openToOrg: true })
  })

  it('RoomsAdminPage shows Everyone-in-org badge on org-wide rooms', async () => {
    stubApi({
      'GET /api/admin/rooms': {
        status: 200,
        body: [
          {
            id: 'r-org',
            kind: 'Shared',
            name: 'All Hands',
            agents: ['a1'],
            people: ['p1', 'p2'],
            owner: 'p1',
            canManage: true,
            archivedAt: null,
            archivedBy: null,
            openToOrg: true,
          },
        ],
      },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Alice', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'a1', displayName: 'Jules' }] },
      'GET /api/rooms': { status: 200, body: [] },
    })

    const { pinia, router } = setupPiniaAndRouter()
    const wrapper = mount(RoomsAdminPage, {
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-open-to-org]').text()).toBe('Everyone in org')
  })

  it('MessageView shows Share button only when canShare is true and emits messageId', async () => {
    const hidden = mount(MessageView, { props: { message: msg() } })
    mounted.push(hidden)
    expect(hidden.find('[data-share-message]').exists()).toBe(false)

    const shown = mount(MessageView, { props: { message: msg(), canShare: true } })
    mounted.push(shown)
    await shown.get('[data-share-message]').trigger('click')
    expect(shown.emitted('share')).toEqual([['m1']])
  })

  it('ShareExcerptDialog previews, lets user edit excerpt/title, and shares to chosen shared room', async () => {
    const { fetchMock } = stubApi({
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
      'POST /api/threads/t1/share/preview': {
        status: 200,
        body: {
          suggestedTitle: 'Weekly launch notes',
          excerpt: '**Jules**: Key blockers cleared.',
          messageCount: 1,
          truncated: false,
          targetRooms: [
            { id: 'r-shared', name: 'Engineering', openToOrg: false },
            { id: 'r-org', name: 'All Hands', openToOrg: true },
          ],
        },
      },
      'GET /api/rooms/r-shared/threads': { status: 200, body: [] },
      'GET /api/rooms/r-org/threads': { status: 200, body: [] },
      'POST /api/threads/t1/share': {
        status: 200,
        body: { roomId: 'r-org', threadId: 't-shared', messageId: 'm-shared' },
      },
    })

    const { pinia, router } = setupPiniaAndRouter()
    const wrapper = mount(ShareExcerptDialog, {
      props: { threadId: 't1', messageIds: ['m1'] },
      global: { plugins: [pinia, router, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    for (let i = 0; i < 6; i++) await flush()

    const dialog = document.querySelector('[role="dialog"]')!
    expect(dialog.querySelector('[data-share-preview-notice]')?.textContent).toContain('Preview before sharing')
    expect(dialog.querySelector('[data-share-rendered-preview]')?.innerHTML).toContain('<strong>Jules</strong>')

    const select = dialog.querySelector('[data-share-target-room]') as HTMLSelectElement
    select.value = 'r-org'
    select.dispatchEvent(new Event('change'))
    await flush()

    const title = dialog.querySelector('[data-share-title]') as HTMLInputElement
    title.value = 'Edited launch notes'
    title.dispatchEvent(new Event('input'))

    const textarea = dialog.querySelector('[data-share-excerpt]') as HTMLTextAreaElement
    textarea.value = 'Trimmed excerpt only.'
    textarea.dispatchEvent(new Event('input'))
    await flush()

    expect(dialog.querySelector('[data-share-rendered-preview]')?.textContent).toContain('Trimmed excerpt only.')

    const submit = [...dialog.querySelectorAll('button')].find((b) => b.textContent?.includes('Share to room'))!
    submit.click()
    for (let i = 0; i < 6; i++) await flush()

    const post = fetchMock.mock.calls.find(([url, init]) => String(url).endsWith('/api/threads/t1/share') && (init?.method ?? 'GET') === 'POST')
    expect(post).toBeDefined()
    expect(JSON.parse(post![1]!.body as string)).toEqual({
      targetRoomId: 'r-org',
      targetThreadId: null,
      title: 'Edited launch notes',
      excerpt: 'Trimmed excerpt only.',
    })
    expect(wrapper.emitted('shared')).toEqual([[{ roomId: 'r-org', threadId: 't-shared' }]])
  })
})
