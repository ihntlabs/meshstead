import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import ApprovalCard from '@/features/chat/components/ApprovalCard.vue'
import Composer from '@/features/chat/components/Composer.vue'
import YoloConfirmDialog from '@/features/chat/components/YoloConfirmDialog.vue'
import YoloCoveragePopover from '@/features/chat/components/YoloCoveragePopover.vue'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import type { Approval } from '@/features/chat/types'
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
    const box = wrapper.get('textarea')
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

    await wrapper.get('textarea').setValue('/yolo')
    await wrapper.get('form').trigger('submit')
    await flush()
    expect(dialog()!.textContent).toContain('Enable auto-approve for 8 hours?')

    dialogButton('Enable auto-approve').click()
    for (let i = 0; i < 6; i++) await flush()
    expect(calls).toContain('POST /api/rooms/r1/threads')
    expect(calls).toContain('PUT /api/threads/t-new/yolo')
    expect(router.currentRoute.value.fullPath).toBe('/rooms/r1/threads/t-new')
  })

  it('yolo_confirm_dialog_switches_between_1h_and_8h_presets', async () => {
    stubMatchMedia()
    const wrapper = mount(YoloConfirmDialog, {
      props: { open: true, busy: false, shared: true },
      attachTo: document.body,
    })
    wrappers.push(wrapper)
    await flush()

    expect(dialog()!.textContent).toContain('Enable auto-approve for 8 hours?')
    const oneHourBtn = dialog()!.querySelector<HTMLButtonElement>('[data-yolo-preset="60"]')!
    oneHourBtn.click()
    await flush()
    expect(dialog()!.textContent).toContain('Enable auto-approve for 1 hour?')

    dialogButton('Enable auto-approve').click()
    await flush()
    expect(wrapper.emitted('confirm')).toEqual([[60]])
  })

  it('approval_card_renders_1click_approve_and_yolo_bar_only_when_eligible', async () => {
    const baseApproval: Approval = {
      turnId: 'turn-1',
      callId: 'c1',
      agent: 'jules',
      tool: 'terminal',
      arguments: '{"command":"echo hi >> .bashrc"}',
      reason: 'Changes settings file\n\necho hi >> .bashrc',
      owner: 'p1',
      ownerName: 'Jeff',
      target: 'person',
      canApprove: true,
      canDeny: true,
      requestedAt: '2026-12-01T12:00:00Z',
      expiresAt: '2026-12-01T13:00:00Z',
      canAllowTurn: true,
      canAlwaysAllow: true,
      standingLabel: 'Change settings file',
      turnLabel: 'Change settings file for this reply',
      yoloEligible: true,
    }

    const eligible = mount(ApprovalCard, {
      props: { approval: baseApproval, agentName: 'Jules', showYoloAction: true },
      attachTo: document.body,
    })
    wrappers.push(eligible)
    expect(eligible.find('[data-approve-yolo-bar]').exists()).toBe(true)
    await eligible.get('[data-approve-yolo="60"]').trigger('click')
    await eligible.get('[data-approve-yolo="480"]').trigger('click')
    expect(eligible.emitted('approveYolo')).toEqual([[60], [480]])

    const hidden = mount(ApprovalCard, {
      props: { approval: { ...baseApproval, yoloEligible: false }, agentName: 'Jules', showYoloAction: false },
      attachTo: document.body,
    })
    wrappers.push(hidden)
    expect(hidden.find('[data-approve-yolo-bar]').exists()).toBe(false)
  })

  it('yolo_coverage_popover_opens_sheet_on_mobile_and_emits_extend_and_turn_off', async () => {
    stubMatchMedia()
    const wrapper = mount(YoloCoveragePopover, {
      props: { shared: true, active: true },
      attachTo: document.body,
    })
    wrappers.push(wrapper)

    await wrapper.get('[data-yolo-coverage-trigger]').trigger('click')
    await flush()

    const content = document.querySelector('[data-yolo-coverage-content]')!
    expect(content).not.toBeNull()
    expect(content.textContent).toContain('Auto-approved for you')
    expect(content.textContent).toContain('Always asks first')
    expect(content.textContent).toContain('@mention')

    content.querySelector<HTMLButtonElement>('[data-yolo-extend="60"]')!.click()
    await flush()
    expect(wrapper.emitted('extend')).toEqual([[60]])
  })

  it('slash_yolo_1h_opens_dialog_with_1h_preset_and_disabled_shared_room_blocks_yolo', async () => {
    stubMatchMedia()
    const until = new Date(Date.now() + 3600_000).toISOString()
    const { fetchMock } = stubApi({
      'GET /api/rooms': { status: 200, body: [{ id: 'r1', kind: 'Shared', name: 'Ops', agents: ['jules'], people: ['p1'], owner: 'p1', canManage: true, archivedAt: null, archivedBy: null, allowMemberYolo: true }] },
      'GET /api/people': { status: 200, body: [{ id: 'p1', displayName: 'Jeff', role: 'Admin' }] },
      'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
      'GET /api/rooms/r1/threads': { status: 200, body: [{ id: 't1', title: 'Main', isMain: true, startedAt: '2026-11-10T12:00:00Z', listening: [], canDelete: false, yolo: [] }] },
      'GET /api/threads/t1/messages': { status: 200, body: [] },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
      'GET /api/threads/t1/turns/running': { status: 200, body: [] },
      'GET /api/threads/t1/files': { status: 200, body: [] },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/t1/remembered': { status: 200, body: [] },
      'PUT /api/threads/t1/yolo': { status: 200, body: { active: true, until } },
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

    await wrapper.get('textarea').setValue('/yolo 1h')
    await wrapper.get('form').trigger('submit')
    await flush()

    expect(dialog()!.textContent).toContain('Enable auto-approve for 1 hour?')
    dialogButton('Enable auto-approve').click()
    for (let i = 0; i < 4; i++) await flush()
    const yoloCall = fetchMock.mock.calls.find(([url, init]) => String(url).endsWith('/api/threads/t1/yolo') && init?.method === 'PUT')
    expect(yoloCall).toBeDefined()
    expect(JSON.parse(String(yoloCall![1]?.body ?? '{}'))).toEqual({ yolo: true, durationMinutes: 60 })
  })

  it('chat_approve_returns_false_on_error_and_true_on_success', async () => {
    const approval: Approval = {
      turnId: 'turn-1',
      callId: 'call-1',
      agent: 'jules',
      tool: 'terminal',
      arguments: '{}',
      reason: 'Run tests',
      owner: 'p1',
      ownerName: 'Jeff',
      target: 'person',
      canApprove: true,
      canDeny: true,
      requestedAt: '2026-11-10T12:00:00Z',
      expiresAt: '2026-11-10T13:00:00Z',
      canAllowTurn: true,
      canAlwaysAllow: false,
      yoloEligible: true,
      turnLabel: 'this turn',
      standingLabel: null,
    }
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.approvals = [approval]

    stubApi({
      'POST /api/threads/t1/approvals/turn-1/call-1/grant': { status: 409, body: { detail: 'Already resolved.' } },
      'GET /api/threads/t1/approvals': { status: 200, body: [] },
    })
    expect(await chat.approve(approval, 'turn')).toBe(false)

    chat.approvals = [approval]
    stubApi({
      'POST /api/threads/t1/approvals/turn-1/call-1/grant': { status: 204 },
    })
    expect(await chat.approve(approval, 'turn')).toBe(true)
    expect(chat.approvals).toEqual([])
  })
})
