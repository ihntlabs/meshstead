import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import Composer from '@/features/chat/components/Composer.vue'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import { flush, queryPlugin, testQueryClient, type Route, stubApi } from './helpers'

const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))
vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

function stubMatchMedia() {
  const mql = { matches: false, media: '', onchange: null, addEventListener: vi.fn(), removeEventListener: vi.fn(), addListener: vi.fn(), removeListener: vi.fn(), dispatchEvent: vi.fn(() => false) }
  vi.stubGlobal('matchMedia', vi.fn(() => mql))
}

const wrappers: VueWrapper[] = []
const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement

describe('ChatPage /yolo command', () => {
  afterEach(() => {
    while (wrappers.length) wrappers.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('intercepts_slash_yolo_and_slash_yolo_off_without_sending_a_chat_message', async () => {
    stubMatchMedia()
    const until = new Date(Date.now() + 8 * 3600_000).toISOString()
    const putYoloRoute: Route = { status: 200, body: { active: true, until } }
    const { calls } = stubApi({
      'GET /api/rooms': { status: 200, body: [{ id: 'r1', kind: 'Private', name: 'Jules', agents: ['jules'], people: ['p1'], owner: null, canManage: false, archivedAt: null, archivedBy: null }] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
      'GET /api/rooms/r1/threads': { status: 200, body: [{ id: 't1', title: 'Chat', startedAt: '2026-11-10T12:00:00Z', listening: [], canDelete: false, yolo: [] }] },
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/remembered': { status: 200, body: [] },
      'PUT /api/threads/t1/yolo': putYoloRoute,
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    useSession().me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Org' }

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', name: 'home', component: { render: () => null } },
        { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
        { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
      ],
    })
    await router.push('/rooms/r1/threads/t1')
    const wrapper = mount(ChatPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: {
          AppSidebar: { template: '<div />' },
          ThreadList: { template: '<div />' },
          NavButton: { template: '<div />' },
          SpeakerAvatar: { template: '<div />' },
          WorkspaceFilesPanel: { template: '<div />' },
          RememberedLines: { template: '<div />' },
        },
      },
      attachTo: document.body,
    })
    wrappers.push(wrapper)
    for (let i = 0; i < 6; i++) await flush()

    const chat = useChat()
    const sendSpy = vi.spyOn(chat, 'send')
    const box = wrapper.get('#composer')
    await box.setValue('/yolo')
    await wrapper.get('form').trigger('submit')
    await flush()

    expect(sendSpy).not.toHaveBeenCalled()
    expect(dialog()!.textContent).toContain('Enable auto-approve for 8 hours?')

    dialogButton('Enable auto-approve').click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls.filter((c) => c === 'PUT /api/threads/t1/yolo')).toHaveLength(1)
    expect(chat.myThreadYolo).not.toBeNull()

    putYoloRoute.body = { active: false, until: null }
    await box.setValue(' /YOLO OFF ')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(sendSpy).not.toHaveBeenCalled()
    expect(calls.filter((c) => c === 'PUT /api/threads/t1/yolo')).toHaveLength(2)
    expect(chat.myThreadYolo).toBeNull()

    // /yolo on is accepted as an alias for /yolo.
    putYoloRoute.body = { active: true, until }
    await box.setValue('/yolo on')
    await wrapper.get('form').trigger('submit')
    await flush()
    expect(sendSpy).not.toHaveBeenCalled()
    expect(dialog()!.textContent).toContain('Enable auto-approve for 8 hours?')
    dialogButton('Cancel').click()
    await flush()

    // /new navigates to a new thread without sending a message.
    await box.setValue('/new')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(sendSpy).not.toHaveBeenCalled()
    expect(router.currentRoute.value.fullPath).toBe('/rooms/r1/new')
  })

  it('typing_slash_opens_command_menu_supports_tab_autocomplete_and_enter_execution', async () => {
    const commands = [
      { command: '/yolo', description: 'Enable auto-approve for 8 hours' },
      { command: '/yolo off', description: 'Turn off yolo mode' },
      { command: '/new', description: 'Start a new conversation' },
    ]
    const wrapper = mount(Composer, { props: { commands }, attachTo: document.body })
    wrappers.push(wrapper)
    const box = wrapper.get('textarea')

    await box.setValue('/')
    const listbox = wrapper.get('ul[aria-label="Slash commands"]')
    expect(listbox.text()).toContain('/yolo')
    expect(listbox.text()).toContain('/yolo off')
    expect(listbox.text()).toContain('/new')

    await box.setValue('/yo')
    expect(wrapper.findAll('[role="option"]').map((o) => o.text())).toEqual([
      '/yoloEnable auto-approve for 8 hours',
      '/yolo offTurn off yolo mode',
    ])

    // Tab autocompletes without sending.
    await box.trigger('keydown', { key: 'Tab' })
    expect((box.element as HTMLTextAreaElement).value).toBe('/yolo')
    expect(wrapper.emitted('send')).toBeUndefined()

    // ArrowDown + Enter executes the selected command immediately.
    await box.trigger('keydown', { key: 'ArrowDown' })
    await box.trigger('keydown', { key: 'Enter' })
    expect(wrapper.emitted('send')).toEqual([['/yolo off']])
    expect((box.element as HTMLTextAreaElement).value).toBe('')
  })

  it('slash_yolo_on_a_new_thread_starts_the_thread_and_enables_yolo', async () => {
    stubMatchMedia()
    const until = new Date(Date.now() + 8 * 3600_000).toISOString()
    const { calls } = stubApi({
      'GET /api/rooms': { status: 200, body: [{ id: 'r1', kind: 'Private', name: 'Jules', agents: ['jules'], people: ['p1'], owner: null, canManage: false, archivedAt: null, archivedBy: null }] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
      'GET /api/rooms/r1/threads': { status: 200, body: [{ id: 't-new', title: 'New conversation', startedAt: '2026-12-02T12:00:00Z', listening: [], canDelete: true, yolo: [] }] },
      'POST /api/rooms/r1/threads': { status: 200, body: { threadId: 't-new' } },
      'GET /api/threads/t-new/messages': { status: 200, body: [] },
      'GET /api/threads/t-new/approvals': { status: 200, body: [] },
      'GET /api/threads/t-new/turns/running': { status: 200, body: [] },
      'GET /api/threads/t-new/files': { status: 200, body: [] },
      'GET /api/threads/t-new/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t-new/remembered': { status: 200, body: [] },
      'PUT /api/threads/t-new/yolo': { status: 200, body: { active: true, until } },
    })

    const pinia = createPinia()
    setActivePinia(pinia)
    useSession().me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Org' }

    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', name: 'home', component: { render: () => null } },
        { path: '/rooms/:roomId', name: 'room', component: { render: () => null } },
        { path: '/rooms/:roomId/new', name: 'new-thread', component: { render: () => null } },
        { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: { render: () => null } },
      ],
    })
    await router.push('/rooms/r1/new')
    const wrapper = mount(ChatPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: {
          AppSidebar: { template: '<div />' },
          ThreadList: { template: '<div />' },
          NavButton: { template: '<div />' },
          SpeakerAvatar: { template: '<div />' },
          WorkspaceFilesPanel: { template: '<div />' },
          RememberedLines: { template: '<div />' },
        },
      },
      attachTo: document.body,
    })
    wrappers.push(wrapper)
    for (let i = 0; i < 6; i++) await flush()

    await wrapper.get('#composer').setValue('/yolo')
    await wrapper.get('form').trigger('submit')
    await flush()
    expect(dialog()!.textContent).toContain('Enable auto-approve for 8 hours?')

    dialogButton('Enable auto-approve').click()
    for (let i = 0; i < 6; i++) await flush()
    expect(calls).toContain('POST /api/rooms/r1/threads')
    expect(calls).toContain('PUT /api/threads/t-new/yolo')
    expect(router.currentRoute.value.fullPath).toBe('/rooms/r1/threads/t-new')
  })
})
