import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import RoomMenu from '@/features/chat/components/RoomMenu.vue'
import RoomRetentionDialog from '@/features/chat/components/RoomRetentionDialog.vue'
import { noticeText } from '@/features/chat/lib/roomNotices'
import ChatPage from '@/features/chat/pages/ChatPage.vue'
import { useChat } from '@/features/chat/store'
import type { Room, RoomNotice } from '@/features/chat/types'
import { openedMenu, queryPlugin, testQueryClient } from './helpers'

const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))
Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

const room = (over: Partial<Room> = {}): Room => ({
  id: 'r1',
  kind: 'Shared',
  name: 'Garden',
  agents: ['a1'],
  people: ['p1', 'p2'],
  owner: 'p1',
  canManage: true,
  archivedAt: null,
  archivedBy: null,
  chatRetentionDays: 0,
  ...over,
})

type Reply = { status: number; body?: unknown }
type Route = Reply | (() => Reply) | { wait: Promise<Reply> }

function stubFetch(routes: Record<string, Route>) {
  const table: Record<string, Route> = {
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms/r1/notices': { status: 200, body: [] },
    'GET /api/rooms/r1/threads': { status: 200, body: [] },
    ...routes,
  }
  const calls: string[] = []
  const bodies: Record<string, unknown> = {}
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}${url.search}`
    calls.push(key)
    if (typeof init?.body === 'string') bodies[key] = JSON.parse(init.body)
    const found = table[key]
    if (!found) return new Response(null, { status: 200 })
    const route = typeof found === 'function' ? found() : 'wait' in found ? await found.wait : found
    return new Response(route.body === undefined ? null : JSON.stringify(route.body), {
      status: route.status,
      headers: { 'Content-Type': 'application/json' },
    })
  }))
  return { calls, bodies, mutations: () => calls.filter((c) => !c.startsWith('GET')) }
}

function held() {
  let release!: (r: Reply) => void
  const wait = new Promise<Reply>((resolve) => { release = resolve })
  return { route: { wait }, release }
}

const wrappers: VueWrapper[] = []
const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const alertDialog = () => document.querySelector('[role="alertdialog"]') as HTMLElement | null
const saveButton = () => document.querySelector('[data-retention-save]') as HTMLButtonElement | null
const confirmButton = () => document.querySelector('[data-testid="confirm-room-retention"]') as HTMLButtonElement | null
const customInput = () => document.querySelector('[data-retention-custom-input]') as HTMLInputElement | null

function setupStore(r: Room, me = 'p1') {
  const pinia = createPinia()
  setActivePinia(pinia)
  useSession().me = { personId: me, displayName: 'Me', role: 'Member', orgName: 'Home' }
  const chat = useChat()
  chat.rooms = [r]
  chat.currentRoomId = r.id
  return { pinia, chat, plugins: [pinia, queryPlugin(testQueryClient())] }
}

function mountRetentionDialog(r: Room) {
  const { plugins, chat } = setupStore(r)
  const w = mount(RoomRetentionDialog, {
    props: { open: true, room: r },
    global: { plugins },
    attachTo: document.body,
  })
  wrappers.push(w)
  return { w, chat }
}

function setPreset(value: string) {
  const w = wrappers[wrappers.length - 1]!
  const select = w.findComponent({ name: 'Select' })
  select.vm.$emit('update:modelValue', value)
  return flushPromises()
}

async function setCustom(value: string) {
  const input = customInput()!
  input.value = value
  input.dispatchEvent(new Event('input'))
  await flushPromises()
}

beforeEach(() => {
  vi.spyOn(toast, 'success').mockImplementation(() => '')
  vi.spyOn(toast, 'error').mockImplementation(() => '')
})

afterEach(() => {
  while (wrappers.length) wrappers.pop()!.unmount()
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('RoomRetentionDialog', () => {
  it('disables_save_when_unchanged_and_prefills_non_preset_custom_value', async () => {
    stubFetch({})
    const off = mountRetentionDialog(room({ chatRetentionDays: 0 }))
    await flushPromises()
    expect(saveButton()!.disabled).toBe(true)

    await setPreset('30')
    expect(document.querySelector('[data-retention-preset]')?.textContent?.trim()).toBe('30 days')
    expect(saveButton()!.disabled).toBe(false)
    await setPreset('0')
    expect(document.querySelector('[data-retention-preset]')?.textContent?.trim()).toBe('Keep indefinitely (default)')
    expect(saveButton()!.disabled).toBe(true)

    off.w.unmount()
    wrappers.pop()

    mountRetentionDialog(room({ chatRetentionDays: 12 }))
    await flushPromises()
    expect(document.querySelector('[data-retention-preset]')?.textContent?.trim()).toBe('Custom (1 to 3,650 days)...')
    expect(customInput()?.value).toBe('12')
    expect(saveButton()!.disabled).toBe(true)

    await setPreset('30')
    expect(document.querySelector('[data-retention-preset]')?.textContent?.trim()).toBe('30 days')
    expect(customInput()).toBeNull()
    await setPreset('custom')
    expect(customInput()?.value).toBe('12')

    await setCustom('0')
    expect(saveButton()!.disabled).toBe(true)
    expect(document.querySelector('[data-retention-error]')?.textContent).toContain('1 to 3,650')

    await setCustom('3651')
    expect(saveButton()!.disabled).toBe(true)

    await setCustom('12.5')
    expect(saveButton()!.disabled).toBe(true)

    await setCustom('14')
    expect(document.querySelector('[data-retention-error]')).toBeNull()
    expect(saveButton()!.disabled).toBe(false)
  })

  it('confirms_before_enabling_with_busy_state_and_room_kind_copy', async () => {
    const slow = held()
    const { mutations, bodies } = stubFetch({ 'PUT /api/rooms/r1/retention': slow.route })
    const { w } = mountRetentionDialog(room({ kind: 'Shared', name: 'Garden', chatRetentionDays: 0 }))
    await flushPromises()

    await setPreset('30')
    saveButton()!.click()
    await flushPromises()

    expect(mutations()).toEqual([])
    const alert = alertDialog()!
    expect(alert.textContent).toContain('Turn on automatic chat deletion?')
    expect(alert.textContent).toContain('Messages, uploaded files, and inactive threads in "Garden" older than 30 days will be permanently deleted for everyone during the next daily sweep (03:52 UTC). Workspace files in /workspace are kept.')
    expect(alert.textContent).not.toMatch(/[—–]/)

    confirmButton()!.click()
    await flushPromises()
    expect(confirmButton()!.disabled).toBe(true)
    expect(confirmButton()!.textContent?.trim()).toBe('Saving...')

    // Simulate the room prop updating to 30 before ConfirmDialog finishes closing.
    await w.setProps({ room: room({ kind: 'Shared', name: 'Garden', chatRetentionDays: 30 }) })
    await flushPromises()
    expect(alertDialog()!.textContent).toContain('Turn on automatic chat deletion?')
    expect(alertDialog()!.textContent).not.toContain('Shortening retention from 30 days to 30 days')

    slow.release({ status: 204 })
    await flushPromises()
    expect(mutations()).toEqual(['PUT /api/rooms/r1/retention'])
    expect(bodies['PUT /api/rooms/r1/retention']).toEqual({ days: 30 })
    expect(toast.success).toHaveBeenCalledWith('Chat retention set to 30 days.')
  })

  it('confirms_before_shortening_for_direct_and_private_rooms', async () => {
    const { mutations, bodies } = stubFetch({ 'PUT /api/rooms/r1/retention': { status: 204 } })
    const direct = mountRetentionDialog(room({ kind: 'Direct', name: 'Amanda', chatRetentionDays: 30 }))
    await flushPromises()
    await setPreset('7')
    saveButton()!.click()
    await flushPromises()

    expect(mutations()).toEqual([])
    expect(alertDialog()!.textContent).toContain('Shorten chat retention?')
    expect(alertDialog()!.textContent).toContain('Shortening retention from 30 days to 7 days will permanently delete messages and uploaded files in your direct chat with Amanda older than 7 days for both of you during the next daily sweep (03:52 UTC).')
    direct.w.unmount()
    wrappers.pop()

    mountRetentionDialog(room({ kind: 'Private', name: 'Atlas', chatRetentionDays: 90 }))
    await flushPromises()
    await setPreset('7')
    saveButton()!.click()
    await flushPromises()
    expect(alertDialog()!.textContent).toContain('Shortening retention from 90 days to 7 days will permanently delete messages, uploaded files, and inactive threads with Atlas older than 7 days during the next daily sweep (03:52 UTC). Workspace files in /workspace are kept.')
    confirmButton()!.click()
    await flushPromises()
    expect(bodies['PUT /api/rooms/r1/retention']).toEqual({ days: 7 })
  })

  it('saves_immediately_when_lengthening_or_disabling_without_confirm_dialog', async () => {
    const { mutations, bodies } = stubFetch({ 'PUT /api/rooms/r1/retention': { status: 204 } })
    const lengthen = mountRetentionDialog(room({ chatRetentionDays: 7 }))
    await flushPromises()
    await setPreset('30')
    saveButton()!.click()
    await flushPromises()
    expect(alertDialog()).toBeNull()
    expect(mutations()).toEqual(['PUT /api/rooms/r1/retention'])
    expect(bodies['PUT /api/rooms/r1/retention']).toEqual({ days: 30 })
    lengthen.w.unmount()
    wrappers.pop()

    mountRetentionDialog(room({ chatRetentionDays: 30 }))
    await flushPromises()
    await setPreset('0')
    saveButton()!.click()
    await flushPromises()
    expect(alertDialog()).toBeNull()
    expect(toast.success).toHaveBeenCalledWith('Chat retention turned off.')
    expect(bodies['PUT /api/rooms/r1/retention']).toEqual({ days: 0 })
    expect(dialog()).toBeNull()
  })
})

describe('room retention notices and menus', () => {
  it('formats_retention_changed_notices_in_plain_language', () => {
    const base: RoomNotice = { at: '2026-12-01T12:00:00Z', kind: 'RetentionChanged', actorName: 'Jeff', subjectName: null }
    expect(noticeText({ ...base, retentionDays: 30 })).toBe('Jeff set chat retention to 30 days')
    expect(noticeText({ ...base, retentionDays: 1 })).toBe('Jeff set chat retention to 1 day')
    expect(noticeText({ ...base, retentionDays: 0 })).toBe('Jeff turned off chat retention')
    expect(noticeText({ ...base, retentionDays: null })).toBe('Jeff updated chat retention')
  })

  it('direct_room_menu_offers_chat_retention_and_shows_notices', async () => {
    stubFetch({
      'GET /api/rooms/r1/notices': {
        status: 200,
        body: [{ at: '2026-12-01T12:00:00Z', kind: 'RetentionChanged', actorName: 'Amanda', subjectName: null, retentionDays: 30 }],
      },
    })
    const directRoom = room({ kind: 'Direct', name: 'Amanda', canManage: false, people: ['p1', 'p2'], chatRetentionDays: 30 })
    const { plugins } = setupStore(directRoom, 'p1')
    const w = mount(RoomMenu, { props: { room: directRoom }, global: { plugins }, attachTo: document.body })
    wrappers.push(w)

    const menu = await openedMenu(async () => {
      await w.get('button[aria-label="Actions for Amanda"]').trigger('click')
      await flushPromises()
    })
    const labels = [...menu.querySelectorAll<HTMLElement>('[role="menuitem"]')].map((e) => e.textContent?.trim())
    expect(labels).toEqual(['Notifications (All)', 'Pin room', 'Move to folder…', 'Chat retention…'])
    await flushPromises()
    expect(menu.textContent).toContain('Amanda set chat retention to 30 days')
  })
})

describe('ChatPage retention indicators', () => {
  async function mountChatPage(r: Room, me = 'p1') {
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/', component: { template: '<div />' } },
        { path: '/rooms/:roomId', component: ChatPage },
        { path: '/rooms/:roomId/threads/:threadId', component: ChatPage },
        { path: '/rooms/:roomId/new', name: 'new-thread', component: ChatPage },
      ],
    })
    const { plugins, chat } = setupStore(r, me)
    stubFetch({
      'GET /api/rooms': { status: 200, body: [r] },
      'GET /api/rooms/r1/threads': { status: 200, body: [] },
      'GET /api/rooms/r1/notices': {
        status: 200,
        body: [{ at: '2026-12-01T12:00:00Z', kind: 'RetentionChanged', actorName: 'Jeff', subjectName: null, retentionDays: r.chatRetentionDays ?? 0 }],
      },
    })
    await router.push('/rooms/r1')
    await router.isReady()
    const w = mount(ChatPage, {
      global: {
        plugins: [...plugins, router],
        stubs: {
          AppShell: { template: '<div><slot /></div>' },
          Conversation: { template: '<div><slot /><slot name="end" /></div>' },
          ThreadList: { template: '<div />' },
          OnboardingChecklist: { template: '<div />' },
          NavButton: { template: '<div />' },
          WorkspaceSwitcherPill: { template: '<div />' },
          DeviceHeaderPill: { template: '<div />' },
          PromptCachePill: { template: '<div />' },
        },
      },
      attachTo: document.body,
    })
    wrappers.push(w)
    await flushPromises()
    return { w, chat }
  }

  it('shows_header_pill_and_mobile_bar_and_opens_dialog_when_editable', async () => {
    const { w } = await mountChatPage(room({ kind: 'Shared', name: 'Garden', canManage: true, chatRetentionDays: 30 }))
    expect(w.get('header p').text()).not.toContain('Auto-deletes after')
    const mobileBar = w.get('[data-room-retention-mobile-bar]')
    expect(mobileBar.element.tagName).toBe('BUTTON')
    expect(mobileBar.text()).toBe('Auto-deletes after 30 days')
    const pill = w.get('[data-room-retention-pill]')
    expect(pill.element.tagName).toBe('BUTTON')
    expect(pill.text()).toBe('Retention: 30 days')
    await pill.trigger('click')
    await flushPromises()
    expect(dialog()?.getAttribute('data-room-retention-dialog')).not.toBeNull()
  })

  it('renders_static_pill_and_mobile_bar_for_non_managing_shared_member_and_notices_for_direct_room', async () => {
    const sharedMember = await mountChatPage(room({ kind: 'Shared', name: 'Garden', canManage: false, chatRetentionDays: 1 }))
    const pill = sharedMember.w.get('[data-room-retention-pill]')
    expect(pill.element.tagName).toBe('SPAN')
    expect(pill.text()).toBe('Retention: 1 day')
    const mobileBar = sharedMember.w.get('[data-room-retention-mobile-bar]')
    expect(mobileBar.element.tagName).toBe('DIV')
    expect(mobileBar.text()).toBe('Auto-deletes after 1 day')
    expect(sharedMember.w.get('header p').text()).not.toContain('Auto-deletes after')
    sharedMember.w.unmount()
    wrappers.pop()

    const direct = await mountChatPage(room({ kind: 'Direct', name: 'Amanda', canManage: false, chatRetentionDays: 30 }))
    expect(direct.w.get('[data-room-retention-mobile-bar]').text()).toBe('Auto-deletes after 30 days')
    expect(direct.w.get('[data-room-retention-pill]').element.tagName).toBe('BUTTON')
    expect(direct.w.text()).toContain('Jeff set chat retention to 30 days')
  })
})
