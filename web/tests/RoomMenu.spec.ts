import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { nextTick } from 'vue'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { useQuickJump } from '@/app/useQuickJump'
import { useSession } from '@/features/auth/store'
import ArchivedBanner from '@/features/chat/components/ArchivedBanner.vue'
import Conversation from '@/features/chat/components/Conversation.vue'
import RoomList from '@/features/chat/components/RoomList.vue'
import RoomMenu from '@/features/chat/components/RoomMenu.vue'
import RoomNotices from '@/features/chat/components/RoomNotices.vue'
import { useChat } from '@/features/chat/store'
import type { Loss, PersonSummary, Room, RoomNotice } from '@/features/chat/types'
import { openedMenu, queryPlugin, testQueryClient } from './helpers'

// Signing in makes the chat store open a hub connection; these specs are about the room's menus, so the hub is a stand-in.
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))
Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

const people: PersonSummary[] = [
  { id: 'p-owner', displayName: 'The owner', role: 'Member' },
  { id: 'p-member', displayName: 'The member', role: 'Member' },
  { id: 'p-neighbour', displayName: 'The neighbour', role: 'Member' },
  { id: 'p-admin', displayName: 'The admin', role: 'Admin' },
  // In the org, not in the room (a member by role): never someone to hand the room to.
  { id: 'p-outsider', displayName: 'The outsider', role: 'Member' },
]
const room = (over: Partial<Room> = {}): Room => ({
  id: 'r1', kind: 'Shared', name: 'Garden', agents: [], people: ['p-owner', 'p-member', 'p-neighbour'], owner: 'p-owner', canManage: false, archivedAt: null, archivedBy: null, ...over,
})
const managed = (over: Partial<Room> = {}) => room({ canManage: true, ...over })
const loss: Loss = { chats: 2, sharedFiles: 3, sharedBytes: 10, workspace: 'hidden', workspaceFiles: null, workspaceBytes: null, backupDays: 30, offBoxCopy: false }
const FIXED_AT = '2026-11-12T12:00:00Z'

type Reply = { status: number; body?: unknown }
type Route = Reply | (() => Reply) | { wait: Promise<Reply> }
const NOTICES = 'GET /api/rooms/r1/notices'
/** Stubs fetch by method, path and query string; records each call as "METHOD /path[?query]" and each body. */
function stubFetch(routes: Record<string, Route>) {
  const table: Record<string, Route> = {
    [NOTICES]: { status: 200, body: [] },
    // What the server lists is what the test set up: a directory read that lost the open room would take the page off it.
    'GET /api/rooms': () => ({ status: 200, body: directory }),
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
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
    if (!found) throw new Error(`unexpected fetch: ${key}`)
    const route = typeof found === 'function' ? found() : 'wait' in found ? await found.wait : found
    return new Response(route.body === undefined ? null : JSON.stringify(route.body), { status: route.status, headers: { 'Content-Type': 'application/json' } })
  }))
  return { calls, bodies, mutations: () => calls.filter((c) => !c.startsWith('GET')) }
}

/** A reply held back until the test lets it go. */
function held() {
  let release!: (r: Reply) => void
  const wait = new Promise<Reply>((resolve) => { release = resolve })
  return { route: { wait }, release }
}

let directory: Room[] = []
const wrappers: VueWrapper[] = []
function setup(r: Room, me: string, roomsInDirectory: Room[] = [r], role: 'Admin' | 'Member' = 'Member') {
  const pinia = createPinia()
  setActivePinia(pinia)
  // The person first: the chat store drops everything it holds when the signed-in person changes.
  useSession().me = { personId: me, displayName: 'Me', role, orgName: 'Home' }
  const chat = useChat()
  chat.rooms = roomsInDirectory
  directory = roomsInDirectory
  chat.people = people
  chat.currentRoomId = r.id
  return { chat, plugins: [pinia, queryPlugin(testQueryClient())] }
}
function mountMenu(r: Room, me: string) {
  const { chat, plugins } = setup(r, me)
  const w = mount(RoomMenu, { props: { room: r }, global: { plugins }, attachTo: document.body })
  wrappers.push(w)
  return { w, chat }
}

const settle = () => flushPromises()
/** Waits for something to be true, instead of guessing how many turns the page needs to get there. */
const until = (check: () => void) => vi.waitFor(check, { timeout: 10_000 })
const newRoomBoxes = () => [...dialog()!.querySelectorAll<HTMLElement>('button[role="checkbox"]')]
const optionLabel = (b: HTMLElement) => b.closest('label')!.textContent!.trim()
/** Opens the new-room dialog from the list and waits for it to be drawn. */
async function openNewRoom(w: VueWrapper) {
  await w.findAll('button').find((b) => b.text() === 'New room')!.trigger('click')
  await until(() => expect(dialog()?.querySelector('input[type="text"]')).not.toBeNull())
}
async function nameNewRoom(value: string) {
  const input = dialog()!.querySelector<HTMLInputElement>('input[type="text"]')!
  input.value = value
  input.dispatchEvent(new Event('input'))
  await nextTick()
}
/** The menu the last openMenu opened: items are looked up inside it, never document-wide, so a menu left over from elsewhere cannot answer. */
let opened: HTMLElement | null = null
async function openMenu(w: VueWrapper, name = 'Garden') {
  const trigger = w.get(`button[aria-label="Actions for ${name}"]`)
  opened = await openedMenu(async () => {
    await trigger.trigger('click')
    await settle()
  })
}
const itemsOf = () => [...opened!.querySelectorAll<HTMLElement>('[role="menuitem"]')]
const menuItems = () => itemsOf().map((e) => e.textContent?.trim())
const menuItem = (label: string) => itemsOf().find((e) => e.textContent?.trim() === label)!
const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement
async function typeName(value: string) {
  const input = dialog()!.querySelector<HTMLInputElement>('input[type="text"]')!
  input.value = value
  input.dispatchEvent(new Event('input'))
  await settle()
}

beforeEach(() => {
  vi.spyOn(toast, 'error').mockImplementation(() => '')
  vi.spyOn(toast, 'success').mockImplementation(() => '')
})
afterEach(() => {
  while (wrappers.length) wrappers.pop()!.unmount()
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('RoomMenu', () => {
  it('a_member_sees_only_leave', async () => {
    stubFetch({})
    const { w } = mountMenu(room(), 'p-member')
    await openMenu(w)
    expect(menuItems()).toEqual(['Notifications (All)', 'Pin room', 'Move to folder…', 'Leave'])
  })

  it('the_owner_sees_every_item', async () => {
    stubFetch({})
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    // The design's order (§7): Leave comes before Delete.
    expect(menuItems()).toEqual(['Notifications (All)', 'Pin room', 'Move to folder…', 'Rename', 'Manage members', 'Manage agents', 'Open to everyone in organization', 'Disable auto-approve in this room', 'Chat retention…', 'Transfer ownership…', 'Reset workspace', 'Archive', 'Leave', 'Delete'])
  })

  it('an_archived_room_offers_restore_in_place_of_archive', async () => {
    stubFetch({})
    const { w } = mountMenu(managed({ archivedAt: FIXED_AT, archivedBy: 'p-owner' }), 'p-owner')
    await openMenu(w)
    expect(menuItems()).toEqual(['Notifications (All)', 'Rename', 'Manage members', 'Manage agents', 'Open to everyone in organization', 'Transfer ownership…', 'Reset workspace', 'Restore', 'Leave', 'Delete'])
  })

  it('an_admin_who_is_not_in_the_room_manages_it_but_has_no_leave', async () => {
    stubFetch({})
    const { w } = mountMenu(managed(), 'p-admin')
    await openMenu(w)
    expect(menuItems()).toEqual(['Notifications (All)', 'Rename', 'Manage members', 'Manage agents', 'Open to everyone in organization', 'Disable auto-approve in this room', 'Chat retention…', 'Transfer ownership…', 'Reset workspace', 'Archive', 'Delete'])
  })

  it('an_open_to_org_room_hides_people_and_leave_and_toggles_visibility', async () => {
    const { mutations } = stubFetch({ 'PUT /api/rooms/r1/open-to-org': { status: 204 } })
    const { w } = mountMenu(managed({ openToOrg: true }), 'p-owner')
    await openMenu(w)
    expect(menuItems()).toEqual(['Notifications (All)', 'Pin room', 'Move to folder…', 'Rename', 'Manage agents', 'Make invite-only', 'Disable auto-approve in this room', 'Chat retention…', 'Transfer ownership…', 'Reset workspace', 'Archive', 'Delete'])
    menuItem('Make invite-only').click()
    await settle()
    expect(mutations()).toEqual(['PUT /api/rooms/r1/open-to-org'])
  })

  it('manager_can_toggle_allow_member_yolo_in_shared_room', async () => {
    const { mutations, bodies } = stubFetch({ 'PUT /api/rooms/r1/allow-member-yolo': { status: 204 } })
    const { w } = mountMenu(managed({ allowMemberYolo: true }), 'p-owner')
    await openMenu(w)
    menuItem('Disable auto-approve in this room').click()
    await settle()
    expect(mutations()).toEqual(['PUT /api/rooms/r1/allow-member-yolo'])
    expect(bodies['PUT /api/rooms/r1/allow-member-yolo']).toEqual({ allowMemberYolo: false })
  })

  it('manage_agents_opens_dialog_and_saves_selected_agents', async () => {
    const { mutations, bodies } = stubFetch({ 'PUT /api/rooms/r1/agents': { status: 204 } })
    const { w, chat } = mountMenu(managed({ agents: ['a1'] }), 'p-owner')
    chat.agents = [
      { id: 'a1', displayName: 'Atlas' },
      { id: 'a2', displayName: 'Beacon' },
    ]
    await openMenu(w)
    menuItem('Manage agents').click()
    await settle()

    expect(dialog()?.textContent).toContain('Agents in Garden')
    const boxes = [...dialog()!.querySelectorAll<HTMLElement>('button[role="checkbox"]')]
    expect(boxes.map((b) => b.getAttribute('data-state'))).toEqual(['checked', 'unchecked'])
    boxes[1]!.click()
    await until(() => expect(boxes[1]!.getAttribute('data-state')).toBe('checked'))
    dialogButton('Save').click()
    await settle()

    expect(mutations()).toEqual(['PUT /api/rooms/r1/agents'])
    expect(bodies['PUT /api/rooms/r1/agents']).toEqual(['a1', 'a2'])
    expect(toast.success).toHaveBeenCalledWith('Agents updated.')
  })

  it('resetting_the_rooms_computer_asks_first', async () => {
    const { mutations } = stubFetch({ 'POST /api/rooms/r1/machine/reset': { status: 204 } })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Reset workspace').click()
    await settle()
    expect(dialog()!.textContent).toContain('Files in /workspace are kept.')
    expect(mutations()).toEqual([])
    dialogButton('Reset').click()
    await settle()
    expect(mutations()).toEqual(['POST /api/rooms/r1/machine/reset'])
    expect(dialog()).toBeNull()
  })

  it('a_private_room_offers_notifications_personal_organization_and_chat_retention', async () => {
    stubFetch({})
    const { w: memberMenu } = mountMenu(room({ kind: 'Private' }), 'p-member')
    await openMenu(memberMenu)
    expect(menuItems()).toEqual(['Notifications (All)', 'Pin room', 'Move to folder…', 'Chat retention…'])

    const archived = mountMenu(room({ kind: 'Private', archivedAt: FIXED_AT, archivedBy: 'p-member' }), 'p-member')
    await openMenu(archived.w)
    expect(menuItems()).toEqual(['Notifications (All)'])

    const { w: outsiderMenu } = mountMenu(room({ kind: 'Private' }), 'p-outsider')
    await openMenu(outsiderMenu)
    expect(menuItems()).toEqual(['Notifications (All)'])
  })

  it('an_owner_who_leaves_is_asked_to_hand_on_first', async () => {
    const { mutations, bodies } = stubFetch({ 'PUT /api/rooms/r1/owner': { status: 204 }, 'POST /api/rooms/r1/leave': { status: 204 } })
    const { w, chat } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Leave').click()
    await settle()

    // The question is up, offers the room's other people (not the owner), and nothing has happened yet.
    expect(dialog()!.textContent).toContain('The member')
    expect(dialog()!.textContent).toContain('The neighbour')
    expect(dialog()!.textContent).not.toContain('The owner')
    // Someone in the org who is not in this room is not offered, nor is an admin who is not in it.
    expect(dialog()!.textContent).not.toContain('The outsider')
    expect(dialog()!.textContent).not.toContain('The admin')
    expect(mutations()).toEqual([])
    // With no one picked, confirming does nothing.
    expect(dialogButton('Transfer and leave').disabled).toBe(true)
    dialogButton('Transfer and leave').click()
    await settle()
    expect(mutations()).toEqual([])

    dialogButton('The member').click()
    await settle()
    dialogButton('Transfer and leave').click()
    await settle()

    expect(mutations()).toEqual(['PUT /api/rooms/r1/owner', 'POST /api/rooms/r1/leave'])
    expect(bodies['PUT /api/rooms/r1/owner']).toEqual({ personId: 'p-member' })
    expect(chat.departed).toMatchObject({ roomId: 'r1', threadId: null, own: true })
  })

  it('a_refused_hand_over_says_why_and_does_not_leave', async () => {
    const { mutations } = stubFetch({
      'PUT /api/rooms/r1/owner': { status: 400, body: { title: 'Only someone in the room can look after it.' } },
    })
    const { w, chat } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Leave').click()
    await settle()
    dialogButton('The member').click()
    await settle()
    dialogButton('Transfer and leave').click()
    await settle()

    expect(toast.error).toHaveBeenCalledWith('Only someone in the room can look after it.')
    expect(mutations()).toEqual(['PUT /api/rooms/r1/owner'])
    expect(chat.departed).toBeNull()
  })

  it('a_member_who_leaves_leaves_at_once_and_the_page_is_told', async () => {
    const { mutations } = stubFetch({ 'POST /api/rooms/r1/leave': { status: 204 } })
    const { w, chat } = mountMenu(room(), 'p-member')
    await openMenu(w)
    menuItem('Leave').click()
    await settle()
    expect(mutations()).toEqual(['POST /api/rooms/r1/leave'])
    // The store sends the page home (as its own doing: the leave toast is the only one).
    expect(chat.departed).toMatchObject({ roomId: 'r1', threadId: null, own: true })
  })

  /** The person comes back to the room later and is taken out of it by someone else: that is not their own leave. */
  async function removedLater(chat: ReturnType<typeof useChat>) {
    chat.departed = null
    chat.currentRoomId = 'r1'
    directory = []
    await chat.loadDirectory()
    return chat.departed
  }

  it('a_finished_leave_is_not_remembered_as_the_persons_own_when_they_are_removed_later', async () => {
    stubFetch({ 'POST /api/rooms/r1/leave': { status: 204 } })
    const { w, chat } = mountMenu(room(), 'p-member')
    await openMenu(w)
    menuItem('Leave').click()
    await settle()
    expect(chat.departed).toMatchObject({ own: true })
    expect(await removedLater(chat)).toMatchObject({ roomId: 'r1', own: false, removed: true })
  })

  it('a_finished_hand_on_and_leave_is_not_remembered_as_the_persons_own_when_they_are_removed_later', async () => {
    stubFetch({ 'PUT /api/rooms/r1/owner': { status: 204 }, 'POST /api/rooms/r1/leave': { status: 204 } })
    const { w, chat } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Leave').click()
    await settle()
    dialogButton('The member').click()
    await settle()
    dialogButton('Transfer and leave').click()
    await settle()
    expect(chat.departed).toMatchObject({ own: true })
    expect(await removedLater(chat)).toMatchObject({ roomId: 'r1', own: false, removed: true })
  })

  it('a_refused_hand_on_and_leave_is_not_remembered_as_the_persons_own_either', async () => {
    stubFetch({ 'PUT /api/rooms/r1/owner': { status: 204 }, 'POST /api/rooms/r1/leave': { status: 409, body: { title: 'Nope.' } } })
    const { w, chat } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Leave').click()
    await settle()
    dialogButton('The member').click()
    await settle()
    dialogButton('Transfer and leave').click()
    await settle()
    expect(chat.departed).toBeNull()
    expect(await removedLater(chat)).toMatchObject({ roomId: 'r1', own: false, removed: true })
  })

  it('a_hand_over_that_went_through_and_a_leave_that_did_not_says_so_and_closes_the_dialog', async () => {
    const { mutations } = stubFetch({
      'PUT /api/rooms/r1/owner': { status: 204 },
      'POST /api/rooms/r1/leave': { status: 409, body: { title: 'Nope.' } },
    })
    const { w, chat } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Leave').click()
    await settle()
    dialogButton('The member').click()
    await settle()
    dialogButton('Transfer and leave').click()
    await settle()

    // Told what happened, and not left in a dialog whose next press would hand the room on a second time (and be refused).
    expect(toast.error).toHaveBeenCalledWith('Ownership transferred, but leaving failed. Try Leave again.')
    expect(dialog()).toBeNull()
    expect(mutations()).toEqual(['PUT /api/rooms/r1/owner', 'POST /api/rooms/r1/leave'])
    expect(chat.departed).toBeNull()
  })

  it('a_hand_over_that_is_refused_keeps_the_dialog_and_says_the_servers_words', async () => {
    stubFetch({ 'PUT /api/rooms/r1/owner': { status: 400, body: { title: 'Pick someone in the room.' } } })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Leave').click()
    await settle()
    dialogButton('The member').click()
    await settle()
    dialogButton('Transfer and leave').click()
    await settle()
    expect(toast.error).toHaveBeenCalledWith('Pick someone in the room.')
    expect(toast.error).not.toHaveBeenCalledWith('Ownership transferred, but leaving failed. Try Leave again.')
    expect(dialog()).not.toBeNull()
  })

  it('a_refused_leave_says_why_and_stays', async () => {
    stubFetch({ 'POST /api/rooms/r1/leave': { status: 409, body: { title: "You're the last person here. Delete the room instead." } } })
    const { w, chat } = mountMenu(room(), 'p-member')
    await openMenu(w)
    menuItem('Leave').click()
    await settle()
    expect(toast.error).toHaveBeenCalledWith("You're the last person here. Delete the room instead.")
    expect(chat.departed).toBeNull()
  })

  it('handing_a_room_over_without_leaving_only_hands_it_over', async () => {
    const { mutations } = stubFetch({ 'PUT /api/rooms/r1/owner': { status: 204 }, 'POST /api/rooms/r1/leave': { status: 204 } })
    const { w, chat } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Transfer ownership…').click()
    await settle()
    dialogButton('The member').click()
    await settle()
    dialogButton('Transfer ownership').click()
    await settle()
    expect(mutations()).toEqual(['PUT /api/rooms/r1/owner'])
    expect(chat.departed).toBeNull()
  })

  it('renaming_sends_the_new_name_and_a_refusal_is_the_servers_sentence', async () => {
    const { bodies } = stubFetch({ 'PUT /api/rooms/r1/name': { status: 204 } })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Rename').click()
    await settle()
    expect(dialog()!.querySelector<HTMLInputElement>('input[type="text"]')!.value).toBe('Garden')
    await typeName('Allotment')
    dialogButton('Save').click()
    await settle()
    expect(bodies['PUT /api/rooms/r1/name']).toEqual({ name: 'Allotment' })
    expect(dialog()).toBeNull()
  })

  it('a_refused_rename_keeps_the_dialog_and_says_why', async () => {
    stubFetch({ 'PUT /api/rooms/r1/name': { status: 400, body: { title: 'A room name is required (up to 100 characters).' } } })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Rename').click()
    await settle()
    await typeName('Allotment')
    dialogButton('Save').click()
    await settle()
    expect(toast.error).toHaveBeenCalledWith('A room name is required (up to 100 characters).')
    expect(dialog()).not.toBeNull()
  })

  it('the_people_dialog_saves_the_checked_people', async () => {
    const { bodies } = stubFetch({ 'PUT /api/rooms/r1/people': { status: 204 } })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Manage members').click()
    await settle()
    const boxes = [...dialog()!.querySelectorAll<HTMLElement>('button[role="checkbox"]')]
    // Everyone in the directory but the person looking is listed; the room's own people are ticked.
    expect(boxes.map((b) => b.getAttribute('data-state'))).toEqual(['checked', 'checked', 'unchecked', 'unchecked'])
    boxes[0]!.click() // the member goes
    boxes[2]!.click() // the admin joins
    await settle()
    dialogButton('Save').click()
    await settle()
    expect(bodies['PUT /api/rooms/r1/people']).toEqual(['p-owner', 'p-neighbour', 'p-admin'])
    expect(dialog()).toBeNull()
  })

  it('the_person_looking_is_not_offered_in_the_people_dialog_and_is_always_in_what_is_saved', async () => {
    const { bodies } = stubFetch({ 'PUT /api/rooms/r1/people': { status: 204 } })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Manage members').click()
    await settle()
    // Taking oneself out is Leave (which hands the room on first), not an unticked box.
    expect(dialog()!.textContent).not.toContain('The owner')
    expect(dialog()!.textContent).toContain('The member')
    for (const box of dialog()!.querySelectorAll<HTMLElement>('button[role="checkbox"]')) if (box.getAttribute('data-state') === 'checked') box.click()
    await settle()
    dialogButton('Save').click()
    await settle()
    expect(bodies['PUT /api/rooms/r1/people']).toEqual(['p-owner'])
  })

  it('an_admin_who_is_not_in_the_room_is_offered_in_the_people_dialog_and_may_add_themselves', async () => {
    const { bodies } = stubFetch({ 'PUT /api/rooms/r1/people': { status: 204 } })
    const { w } = mountMenu(managed(), 'p-admin')
    await openMenu(w)
    menuItem('Manage members').click()
    await settle()
    expect(dialog()!.textContent).toContain('The admin')
    const boxes = [...dialog()!.querySelectorAll<HTMLElement>('button[role="checkbox"]')]
    boxes[boxes.length - 2]!.click() // the admin: p-outsider is last, p-admin before it
    await settle()
    dialogButton('Save').click()
    await settle()
    expect(bodies['PUT /api/rooms/r1/people']).toEqual(['p-owner', 'p-member', 'p-neighbour', 'p-admin'])
  })

  it('an_admin_who_is_not_in_the_room_is_not_added_by_editing_its_people', async () => {
    // Editing another room's people must not quietly make the editor a member (which would show them the room's history).
    const { bodies } = stubFetch({ 'PUT /api/rooms/r1/people': { status: 204 } })
    const { w } = mountMenu(managed(), 'p-admin')
    await openMenu(w)
    menuItem('Manage members').click()
    await settle()
    const boxes = [...dialog()!.querySelectorAll<HTMLElement>('button[role="checkbox"]')]
    boxes[1]!.click() // the member goes; the admin is left unticked
    await settle()
    dialogButton('Save').click()
    await settle()
    expect(bodies['PUT /api/rooms/r1/people']).toEqual(['p-owner', 'p-neighbour'])
  })

  it('someone_who_became_a_member_while_the_people_dialog_was_open_stays_in_what_they_save', async () => {
    const { bodies } = stubFetch({ 'PUT /api/rooms/r1/people': { status: 204 } })
    const r = managed()
    const { w } = mountMenu(r, 'p-admin')
    await openMenu(w)
    menuItem('Manage members').click()
    await settle()
    // Another admin adds them while the dialog is up: they are a member now and are no longer in the dialog's list.
    await w.setProps({ room: { ...r, people: [...r.people, 'p-admin'] } })
    await settle()
    expect(dialog()!.textContent).not.toContain('The admin')
    dialogButton('Save').click()
    await settle()
    expect(bodies['PUT /api/rooms/r1/people']).toContain('p-admin')
  })

  it('a_refused_people_change_says_why', async () => {
    stubFetch({ 'PUT /api/rooms/r1/people': { status: 409, body: { title: 'Hand this room to someone before you leave.' } } })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Manage members').click()
    await settle()
    dialog()!.querySelectorAll<HTMLElement>('button[role="checkbox"]')[0]!.click()
    await settle()
    dialogButton('Save').click()
    await settle()
    expect(toast.error).toHaveBeenCalledWith('Hand this room to someone before you leave.')
  })

  /** Rejections nothing handled while a test runs. */
  function collectUnhandled() {
    const seen: unknown[] = []
    const on = (reason: unknown) => seen.push(reason)
    process.on('unhandledRejection', on)
    return { seen, stop: () => process.off('unhandledRejection', on) }
  }

  it('a_saved_people_change_whose_directory_read_fails_leaves_no_unhandled_rejection', async () => {
    stubFetch({ 'PUT /api/rooms/r1/people': { status: 204 }, 'GET /api/rooms': { status: 500, body: { title: 'down' } } })
    const { w } = mountMenu(managed(), 'p-owner')
    const watching = collectUnhandled()
    try {
      await openMenu(w)
      menuItem('Manage members').click()
      await settle()
      dialogButton('Save').click()
      await until(() => expect(toast.success).toHaveBeenCalledWith('People updated. Anyone removed can no longer see this room.'))
      await settle()
      expect(watching.seen).toEqual([])
    } finally {
      watching.stop()
    }
  })

  it('an_archive_whose_directory_read_fails_leaves_no_unhandled_rejection', async () => {
    stubFetch({ 'POST /api/rooms/r1/archive': { status: 204 }, 'GET /api/rooms': { status: 500, body: { title: 'down' } } })
    const { w } = mountMenu(managed(), 'p-owner')
    const watching = collectUnhandled()
    try {
      await openMenu(w)
      menuItem('Archive').click()
      await until(() => expect(toast.success).toHaveBeenCalledWith('Room archived.'))
      await settle()
      expect(watching.seen).toEqual([])
    } finally {
      watching.stop()
    }
  })

  it('archive_from_the_menu_archives_the_room', async () => {
    const { mutations } = stubFetch({ 'POST /api/rooms/r1/archive': { status: 204 } })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Archive').click()
    await settle()
    expect(mutations()).toEqual(['POST /api/rooms/r1/archive'])
  })

  it('restore_from_the_menu_restores_the_room', async () => {
    const { mutations } = stubFetch({ 'POST /api/rooms/r1/restore': { status: 204 } })
    const { w } = mountMenu(managed({ archivedAt: FIXED_AT, archivedBy: 'p-owner' }), 'p-owner')
    await openMenu(w)
    menuItem('Restore').click()
    await settle()
    expect(mutations()).toEqual(['POST /api/rooms/r1/restore'])
  })

  it('archive_instead_archives_and_does_not_delete', async () => {
    const { mutations } = stubFetch({
      'GET /api/rooms/r1/loss': { status: 200, body: loss },
      'POST /api/rooms/r1/archive': { status: 204 },
      'DELETE /api/rooms/r1': { status: 200, body: { roomId: 'r1', requestedAt: FIXED_AT, completedAt: null } },
    })
    const { w, chat } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Delete').click()
    await settle()
    dialogButton('Archive instead').click()
    await settle()
    expect(mutations()).toEqual(['POST /api/rooms/r1/archive'])
    expect(dialog()).toBeNull()
    expect(chat.departed).toBeNull()
  })

  it('archive_instead_is_held_while_the_archive_is_on_its_way', async () => {
    const slow = held()
    const { mutations } = stubFetch({ 'GET /api/rooms/r1/loss': { status: 200, body: loss }, 'POST /api/rooms/r1/archive': slow.route })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Delete').click()
    await settle()
    // The workspace is not known to be empty, so Delete waits for the room's name; typed, it is ready (the control).
    expect(dialogButton('Delete').disabled).toBe(true)
    await typeName('Garden')
    expect(dialogButton('Delete').disabled).toBe(false)
    expect(dialogButton('Archive instead').disabled).toBe(false)
    dialogButton('Archive instead').click()
    await settle()
    // Held: a second press does nothing, and neither does Delete's confirm, though its name is typed.
    expect(dialogButton('Archive instead').disabled).toBe(true)
    dialogButton('Archive instead').click()
    await settle()
    expect(mutations()).toEqual(['POST /api/rooms/r1/archive'])
    expect(dialogButton('Delete').disabled).toBe(true)
    dialogButton('Delete').click()
    await settle()
    expect(mutations()).toEqual(['POST /api/rooms/r1/archive'])
    slow.release({ status: 204 })
    await settle()
    expect(mutations()).toEqual(['POST /api/rooms/r1/archive'])
    expect(dialog()).toBeNull()
  })

  it('an_archived_room_is_not_offered_archive_instead', async () => {
    stubFetch({ 'GET /api/rooms/r1/loss': { status: 200, body: loss } })
    const { w } = mountMenu(managed({ archivedAt: FIXED_AT, archivedBy: 'p-owner' }), 'p-owner')
    await openMenu(w)
    menuItem('Delete').click()
    await settle()
    expect(dialog()!.textContent).not.toContain('Archive instead')
  })

  it('deleting_asks_for_the_name_then_deletes_and_the_page_leaves', async () => {
    const { mutations } = stubFetch({
      'GET /api/rooms/r1/loss': { status: 200, body: loss },
      'DELETE /api/rooms/r1': { status: 200, body: { roomId: 'r1', requestedAt: FIXED_AT, completedAt: null } },
    })
    const { w, chat } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Delete').click()
    await settle()
    expect(dialog()!.textContent).toContain("3 files were shared in this room's 2 chats.")
    // The member's dialog names the server's number of days, not the number-less sentence.
    expect(dialog()!.textContent).toContain('This cannot be undone. Deleted data is purged from backups within 30 days.')
    expect(dialog()!.textContent).not.toContain('after the retention period')
    expect(document.getElementById(dialog()!.getAttribute('aria-describedby')!)?.textContent?.trim()).toBe('This cannot be undone. Deleted data is purged from backups within 30 days.')
    expect(dialogButton('Delete').disabled).toBe(true)
    await typeName('Garden')
    expect(dialogButton('Delete').disabled).toBe(false)
    expect(mutations()).toEqual([])

    dialogButton('Delete').click()
    await settle()
    expect(mutations()).toEqual(['DELETE /api/rooms/r1'])
    expect(chat.departed).toMatchObject({ roomId: 'r1', threadId: null })
  })

  it('a_failed_delete_keeps_the_room_and_says_why', async () => {
    stubFetch({
      'GET /api/rooms/r1/loss': { status: 200, body: loss },
      'DELETE /api/rooms/r1': { status: 409, body: { title: 'Something is still running in this room.' } },
    })
    const { w, chat } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Delete').click()
    await settle()
    await typeName('Garden')
    dialogButton('Delete').click()
    await settle()
    expect(toast.error).toHaveBeenCalledWith('Something is still running in this room.')
    expect(chat.departed).toBeNull()
    expect(dialog()).not.toBeNull()
  })

  it('a_non_member_admin_gets_no_counts_and_must_type_the_name', async () => {
    const { calls, mutations } = stubFetch({
      'GET /api/rooms/r1/loss': { status: 404 },
      'DELETE /api/rooms/r1': { status: 200, body: { roomId: 'r1', requestedAt: FIXED_AT, completedAt: null } },
    })
    const { w } = mountMenu(managed(), 'p-admin')
    await openMenu(w)
    menuItem('Delete').click()
    await settle()

    expect(calls).toContain('GET /api/rooms/r1/loss')
    // A refusal to count is not a failure and not "still reading": no counts, no error, the name is what stands in the way.
    expect(dialog()!.textContent).not.toContain('were shared')
    expect(dialog()!.textContent).not.toContain('Reading what this deletes')
    expect(dialog()!.textContent).not.toContain('Could not load deletion summary')
    expect(toast.error).not.toHaveBeenCalled()
    // The dialog still says it is irreversible, with no number to give, as the dialog's own description.
    const sentence = 'This cannot be undone. Deleted data is purged from backups after the retention period.'
    expect(dialog()!.textContent).toContain(sentence)
    expect(dialog()!.textContent).not.toContain('backups within')
    const describedBy = dialog()!.getAttribute('aria-describedby')
    expect(describedBy).toBeTruthy()
    expect(document.getElementById(describedBy!)?.textContent?.trim()).toBe(sentence)
    expect(dialogButton('Delete').disabled).toBe(true)
    await typeName('Garden')
    expect(dialogButton('Delete').disabled).toBe(false)
    dialogButton('Delete').click()
    await settle()
    expect(mutations()).toEqual(['DELETE /api/rooms/r1'])
  })

  it('a_failed_count_says_so_instead_of_reading_forever', async () => {
    stubFetch({ 'GET /api/rooms/r1/loss': { status: 500, body: { title: 'The server could not count.' } } })
    const { w } = mountMenu(managed(), 'p-owner')
    await openMenu(w)
    menuItem('Delete').click()
    await settle()
    expect(dialog()!.textContent).toContain('Could not load deletion summary.')
    expect(dialog()!.textContent).not.toContain('Reading what this deletes')
  })
})

describe('the archived banner', () => {
  const mountBanner = (r: Room) => {
    const { plugins } = setup(r, 'p-owner')
    useChat().people = [...people]
    const w = mount(ArchivedBanner, { props: { room: r }, global: { plugins }, attachTo: document.body })
    wrappers.push(w)
    return w
  }

  it('an_archived_room_shows_the_banner_and_restore_only_to_a_manager', async () => {
    const { mutations } = stubFetch({ 'POST /api/rooms/r1/restore': { status: 204 } })
    const manager = mountBanner(managed({ archivedAt: FIXED_AT, archivedBy: 'p-admin' }))
    expect(manager.text()).toContain('Archived by The admin on November 12. Read-only.')
    const restore = manager.findAll('button').find((b) => b.text() === 'Restore')
    expect(restore).toBeDefined()
    await restore!.trigger('click')
    await settle()
    expect(mutations()).toEqual(['POST /api/rooms/r1/restore'])

    const member = mountBanner(room({ archivedAt: FIXED_AT, archivedBy: 'p-admin' }))
    expect(member.text()).toContain('Archived by The admin on November 12. Read-only.')
    expect(member.findAll('button').find((b) => b.text() === 'Restore')).toBeUndefined()
  })

  it('a_failed_restore_says_why', async () => {
    stubFetch({ 'POST /api/rooms/r1/restore': { status: 409, body: { title: 'That room is not archived.' } } })
    const w = mountBanner(managed({ archivedAt: FIXED_AT, archivedBy: 'p-admin' }))
    await w.findAll('button').find((b) => b.text() === 'Restore')!.trigger('click')
    await settle()
    expect(toast.error).toHaveBeenCalledWith('That room is not archived.')
  })
})

// The new-room tests poll for up to 10 s, so a test is allowed longer than the default 5 s.
describe('the room list', { timeout: 30_000 }, () => {
  const mountList = (rooms: Room[], role: 'Admin' | 'Member' = 'Member', me = 'p-owner') => {
    const { plugins } = setup(rooms[0]!, me, rooms, role)
    const w = mount(RoomList, { global: { plugins }, attachTo: document.body })
    wrappers.push(w)
    return w
  }
  const kitchen = room({ id: 'r2', name: 'Kitchen table' })
  const attic = room({ id: 'r3', name: 'Old attic', archivedAt: FIXED_AT, archivedBy: 'p-owner' })

  it('archived_rooms_are_listed_under_archived_not_in_the_sidebar', async () => {
    stubFetch({})
    const w = mountList([kitchen, attic])
    const together = w.get('section[aria-label="Rooms"]')
    expect(together.text()).toContain('Kitchen table')
    expect(w.text()).not.toContain('Old attic')

    await w.findAll('button').find((b) => b.text().startsWith('Archived'))!.trigger('click')
    const archived = w.get('section[aria-label="Archived"]')
    expect(archived.text()).toContain('Old attic')
    expect(archived.text()).not.toContain('Kitchen table')
    expect(together.text()).not.toContain('Old attic')
    // An archived room opens like any other.
    await archived.findAll('button').find((b) => b.text().includes('Old attic'))!.trigger('click')
    expect(w.emitted('openRoom')).toEqual([['r3']])
  })

  it('the_archived_toggle_names_the_list_it_shows', async () => {
    stubFetch({})
    const w = mountList([kitchen, attic])
    const toggle = w.findAll('button').find((b) => b.text().startsWith('Archived'))!
    const controls = toggle.attributes('aria-controls')
    expect(controls).toBeTruthy()
    // Closed: the element it controls is there and holds nothing; open: it holds the archived room.
    expect(document.getElementById(controls!)?.textContent).not.toContain('Old attic')
    await toggle.trigger('click')
    expect(document.getElementById(controls!)?.textContent).toContain('Old attic')
    expect(toggle.attributes('aria-expanded')).toBe('true')
  })

  const newRoomButton = (w: VueWrapper) => w.findAll('button').find((b) => b.text() === 'New room')

  it('anyone_signed_in_can_start_a_shared_room', async () => {
    stubFetch({ 'POST /api/rooms': { status: 201, body: { roomId: 'r9' } } })
    // Whatever their role, and whether or not they look after the room listed.
    for (const [role, me] of [['Member', 'p-owner'], ['Member', 'p-neighbour'], ['Admin', 'p-admin']] as const) {
      const w = mountList([kitchen], role, me)
      expect(newRoomButton(w), `${role} ${me}`).toBeDefined()
    }

    const { calls, bodies } = stubFetch({ 'POST /api/rooms': { status: 201, body: { roomId: 'r9' } } })
    const w = mountList([kitchen])
    useChat().agents = [{ id: 'a1', displayName: 'The cartographer' }]
    await openNewRoom(w)
    await nameNewRoom('Allotment')
    // Pick a person and the agent.
    const boxes = newRoomBoxes()
    boxes.find((b) => optionLabel(b) === 'The member')!.click()
    boxes.find((b) => optionLabel(b) === 'The cartographer')!.click()
    await until(() => expect(newRoomBoxes().filter((b) => b.getAttribute('data-state') === 'checked').map(optionLabel)).toEqual(['The member', 'The cartographer']))
    await until(() => expect(dialogButton('Create room').disabled).toBe(false))
    dialogButton('Create room').click()
    // The new room is opened once it exists and the directory has been read again; that is the last thing the dialog does.
    await until(() => expect(w.emitted('openRoom')).toEqual([['r9']]))

    expect(bodies['POST /api/rooms']).toEqual({ name: 'Allotment', people: ['p-member'], agents: ['a1'] })
    expect(calls.filter((c) => c === 'GET /api/rooms').length).toBeGreaterThan(0)
    await until(() => expect(dialog()).toBeNull())
    expect(toast.success).toHaveBeenCalledWith('Allotment created.')
  })

  it('a_member_with_no_shared_rooms_can_still_start_one', () => {
    stubFetch({})
    const { plugins } = setup(room({ kind: 'Private', id: 'r8', name: 'Cartographer' }), 'p-owner', [], 'Member')
    const w = mount(RoomList, { global: { plugins }, attachTo: document.body })
    wrappers.push(w)
    expect(w.get('section[aria-label="Rooms"]').text()).toContain('New room')
  })

  it('the_creator_is_not_offered_in_the_new_room_dialog', async () => {
    stubFetch({})
    const w = mountList([kitchen])
    await openNewRoom(w)
    // Everyone else is offered; the server adds the creator, so they are not a choice.
    expect(newRoomBoxes().map(optionLabel)).toEqual([
      'Everyone in organizationAutomatically includes current and future members',
      'The member',
      'The neighbour',
      'The admin',
      'The outsider',
    ])
  })

  it('a_refused_new_room_keeps_the_dialog_and_says_why', async () => {
    stubFetch({ 'POST /api/rooms': { status: 400, body: { title: 'A room name is required (up to 100 characters).' } } })
    const w = mountList([kitchen])
    await openNewRoom(w)
    await nameNewRoom('Allotment')
    await until(() => expect(dialogButton('Create room').disabled).toBe(false))
    dialogButton('Create room').click()
    await until(() => expect(toast.error).toHaveBeenCalledWith('A room name is required (up to 100 characters).'))
    expect(dialog()).not.toBeNull()
    expect(w.emitted('openRoom')).toBeUndefined()
  })

  it('with_nothing_archived_there_is_no_archived_toggle', () => {
    stubFetch({})
    const w = mountList([kitchen])
    expect(w.findAll('button').some((b) => b.text().startsWith('Archived'))).toBe(false)
  })

  it('quick_jump_button_opens_quick_jump_dialog', async () => {
    stubFetch({})
    const { open } = useQuickJump()
    open.value = false
    const w = mountList([kitchen])
    await w.get('[data-quick-jump]').trigger('click')
    expect(open.value).toBe(true)
    open.value = false
  })

  it('collapsible_sections_persist_to_localStorage_and_show_unread_badge_when_collapsed', async () => {
    localStorage.removeItem('meshstead.sidebar.collapsed')
    stubFetch({})
    const unreadKitchen = room({ id: 'r2', name: 'Kitchen table', unreadCount: 4 })
    const w = mountList([unreadKitchen])

    const together = w.get('section[aria-label="Rooms"]')
    expect(together.text()).toContain('Kitchen table')
    expect(together.find('[data-section-unread]').exists()).toBe(false)

    await w.get('[data-section-toggle="shared"]').trigger('click')
    expect(together.text()).not.toContain('Kitchen table')
    expect(together.get('[data-section-unread]').text()).toBe('4')
    expect(JSON.parse(localStorage.getItem('meshstead.sidebar.collapsed')!)).toEqual({
      agents: false,
      people: false,
      shared: true,
    })

    // Re-mounting reads persisted collapsed state from localStorage.
    const w2 = mountList([unreadKitchen])
    expect(w2.get('section[aria-label="Rooms"]').text()).not.toContain('Kitchen table')
    expect(w2.get('section[aria-label="Rooms"] [data-section-unread]').text()).toBe('4')
    localStorage.removeItem('meshstead.sidebar.collapsed')
  })
})

describe('the composer', () => {
  const mountConversation = (r: Room) => {
    const { plugins } = setup(r, 'p-owner')
    const w = mount(Conversation, { global: { plugins }, attachTo: document.body })
    wrappers.push(w)
    return w
  }

  it('the_composer_is_disabled_in_an_archived_room', () => {
    stubFetch({})
    const archived = mountConversation(room({ archivedAt: FIXED_AT, archivedBy: 'p-owner' }))
    expect((archived.get('textarea').element as HTMLTextAreaElement).disabled).toBe(true)
    archived.unmount()
    wrappers.pop()
    // Control: the same room, not archived, can be written in.
    const open = mountConversation(room())
    expect((open.get('textarea').element as HTMLTextAreaElement).disabled).toBe(false)
  })

  it('an_archived_room_says_so_in_the_composer', () => {
    stubFetch({})
    const archived = mountConversation(room({ archivedAt: FIXED_AT, archivedBy: 'p-owner' }))
    expect(archived.get('textarea').attributes('placeholder')).toBe('This room is archived.')
    archived.unmount()
    wrappers.pop()
    expect(mountConversation(room()).get('textarea').attributes('placeholder')).toBe('Message Garden')
  })

  it('the_end_slot_comes_after_the_messages', () => {
    stubFetch({})
    const { plugins, chat } = setup(room(), 'p-member')
    chat.currentThreadId = 't1'
    chat.messages = [{ messageId: 'm1', threadId: 't1', authorKind: 'Person', authorId: 'p-owner', authorName: 'The owner', text: 'Plant the beans', at: FIXED_AT, turnId: null }]
    const w = mount(Conversation, { global: { plugins }, slots: { end: '<p data-end>Latest notice</p>' }, attachTo: document.body })
    wrappers.push(w)
    const message = [...document.querySelectorAll('.row')].find((r) => r.textContent?.includes('Plant the beans'))!
    const end = w.get('[data-end]').element
    expect(message).toBeDefined()
    // The notice closes the conversation: it follows the last message row in the page.
    expect(message.compareDocumentPosition(end) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })
})

describe('room notices', () => {
  const notice = (over: Partial<RoomNotice>): RoomNotice => ({ at: FIXED_AT, kind: 'OwnerChanged', actorName: 'The admin', subjectName: 'The member', ...over })
  const mountNotices = (notices: RoomNotice[], mode: 'latest' | 'all' = 'latest') => {
    stubFetch({ [NOTICES]: { status: 200, body: notices } })
    const { plugins } = setup(room(), 'p-member')
    const w = mount(RoomNotices, { props: { roomId: 'r1', mode }, global: { plugins }, attachTo: document.body })
    wrappers.push(w)
    return w
  }

  it('a_hand_over_notice_reads_as_the_design_says', async () => {
    const w = mountNotices([notice({})])
    await settle()
    expect(w.text()).toContain('The member is now room owner')
  })

  it('each_notice_reads_as_the_design_says', async () => {
    const w = mountNotices(
      [
        notice({ kind: 'AdminJoined', actorName: 'The admin', subjectName: 'The admin' }),
        notice({ kind: 'Restored', actorName: 'The owner', subjectName: null }),
        notice({ kind: 'Archived', actorName: 'The owner', subjectName: null }),
        notice({ kind: 'OwnerChanged' }),
      ],
      'all',
    )
    await settle()
    expect(w.findAll('[data-notice]').map((n) => n.text().replace(/\s+/g, ' ').trim())).toEqual([
      expect.stringContaining('The admin joined as room owner'),
      expect.stringContaining('The owner restored this room'),
      expect.stringContaining('The owner archived this room'),
      expect.stringContaining('The member is now room owner'),
    ])
  })

  it('the_conversation_shows_only_the_newest_as_a_plain_line_with_no_avatar', async () => {
    const w = mountNotices([notice({ kind: 'Archived', actorName: 'The owner', subjectName: null }), notice({})])
    await settle()
    expect(w.findAll('[data-notice]')).toHaveLength(1)
    expect(w.text()).toContain('The owner archived this room')
    expect(w.text()).not.toContain('is now room owner')
    expect(w.find('img, svg, [data-slot="avatar"], [role="img"]').exists()).toBe(false)
  })

  it('a_notice_with_no_wording_in_the_design_is_not_shown', async () => {
    const w = mountNotices([notice({ kind: 'Renamed' }), notice({ kind: 'PeopleChanged' })])
    await settle()
    expect(w.find('[data-notice]').exists()).toBe(false)
  })

  it('a_room_with_no_notices_for_this_person_shows_nothing_and_no_error', async () => {
    stubFetch({ [NOTICES]: { status: 404 } })
    const { plugins } = setup(room(), 'p-admin')
    const w = mount(RoomNotices, { props: { roomId: 'r1', mode: 'latest' }, global: { plugins }, attachTo: document.body })
    wrappers.push(w)
    await settle()
    expect(w.find('[data-notice]').exists()).toBe(false)
    expect(toast.error).not.toHaveBeenCalled()
  })
})
