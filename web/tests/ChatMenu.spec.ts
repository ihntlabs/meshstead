import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import ChatMenu from '@/features/chat/components/ChatMenu.vue'
import ThreadList from '@/features/chat/components/ThreadList.vue'
import { useChat } from '@/features/chat/store'
import type { Loss, Thread } from '@/features/chat/types'
import { queryPlugin, testQueryClient } from './helpers'

const thread = (id: string, over: Partial<Thread> = {}): Thread => ({ id, title: `Chat ${id}`, startedAt: '2026-11-11T19:47:00Z', listening: [], canDelete: false, ...over })
const loss: Loss = { chats: 1, sharedFiles: 2, sharedBytes: 10, workspace: 'hidden', workspaceFiles: null, workspaceBytes: null, backupDays: 30, offBoxCopy: false }

type Reply = { status: number; body?: unknown }
/** Stubs fetch by method, path and whether the query string says `hidden=true`, and records each call as "METHOD /path[?query]". */
function stubFetch(routes: Record<string, Reply>) {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}${url.search}`
    calls.push(key)
    const route = routes[key]
    if (!route) throw new Error(`unexpected fetch: ${key}`)
    return new Response(route.body === undefined ? null : JSON.stringify(route.body), { status: route.status, headers: { 'Content-Type': 'application/json' } })
  }))
  return calls
}

const wrappers: VueWrapper[] = []
function setup(threads: Thread[], roomKind: 'Private' | 'Shared' = 'Shared') {
  const pinia = createPinia()
  setActivePinia(pinia)
  const chat = useChat()
  chat.rooms = [{ id: 'r1', kind: roomKind, name: 'Garden', agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
  chat.currentRoomId = 'r1'
  chat.threads = threads
  return { chat, plugins: [pinia, queryPlugin(testQueryClient())] }
}
const mountMenu = (t: Thread) => {
  const { plugins, chat } = setup([t])
  const w = mount(ChatMenu, { props: { thread: t }, global: { plugins }, attachTo: document.body })
  wrappers.push(w)
  return { w, chat }
}
const mountList = (threads: Thread[], roomKind: 'Private' | 'Shared' = 'Shared') => {
  const { plugins, chat } = setup(threads, roomKind)
  const w = mount(ThreadList, { global: { plugins }, attachTo: document.body })
  wrappers.push(w)
  return { w, chat }
}

const settle = async () => { for (let i = 0; i < 4; i++) await flushPromises() }
async function openMenu(w: VueWrapper, title: string) {
  const trigger = w.get(`button[aria-label="Actions for ${title}"]`)
  await trigger.trigger('click')
  await settle()
}
const menuItems = () => [...document.querySelectorAll('[role="menuitem"]')].map((e) => e.textContent?.trim())
const menuItem = (label: string) => [...document.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((e) => e.textContent?.trim() === label)!
const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement

beforeEach(() => vi.spyOn(toast, 'error').mockImplementation(() => ''))
afterEach(() => {
  while (wrappers.length) wrappers.pop()!.unmount()
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('ChatMenu', () => {
  it('the_starter_sees_delete_and_everyone_else_sees_hide', async () => {
    stubFetch({})
    const starter = mountMenu(thread('t1', { canDelete: true }))
    await openMenu(starter.w, 'Chat t1')
    expect(menuItems()).toEqual(['Delete this chat'])
    starter.w.unmount()
    wrappers.pop()
    document.body.innerHTML = ''

    const member = mountMenu(thread('t2', { canDelete: false }))
    await openMenu(member.w, 'Chat t2')
    expect(menuItems()).toEqual(['Hide for me'])
  })

  it('hiding_takes_the_chat_off_the_list_for_this_person', async () => {
    const calls = stubFetch({ 'PUT /api/threads/t2/hidden': { status: 204 } })
    const { w, chat } = mountList([thread('t1', { canDelete: true }), thread('t2')])
    await openMenu(w, 'Chat t2')
    menuItem('Hide for me').click()
    await settle()
    expect(calls).toContain('PUT /api/threads/t2/hidden')
    expect(chat.threads.map((t) => t.id)).toEqual(['t1'])
    expect(w.text()).not.toContain('Chat t2')
  })

  it('deleting_removes_the_chat_from_the_list', async () => {
    const calls = stubFetch({
      'GET /api/threads/t1/loss': { status: 200, body: loss },
      'DELETE /api/threads/t1': { status: 200, body: { threadId: 't1', requestedAt: '2026-11-12T10:00:00Z', completedAt: null } },
    })
    const { w, chat } = mountList([thread('t1', { canDelete: true }), thread('t2')])
    await openMenu(w, 'Chat t1')
    menuItem('Delete this chat').click()
    await settle()
    // The question is up, with the counts the server gave, and nothing is deleted until it is answered.
    expect(dialog()!.textContent).toContain('2 files were shared in this chat.')
    expect(calls).not.toContain('DELETE /api/threads/t1')
    expect(chat.threads.map((t) => t.id)).toEqual(['t1', 't2'])

    dialogButton('Delete').click()
    await settle()

    expect(calls).toContain('DELETE /api/threads/t1')
    expect(chat.threads.map((t) => t.id)).toEqual(['t2'])
    expect(w.text()).not.toContain('Chat t1')
    expect(w.text()).toContain('Chat t2')
  })

  it('a_failed_delete_keeps_the_chat_and_says_why', async () => {
    stubFetch({
      'GET /api/threads/t1/loss': { status: 200, body: loss },
      'DELETE /api/threads/t1': { status: 409, body: { title: 'Something is still running in this chat.' } },
    })
    const { w, chat } = mountList([thread('t1', { canDelete: true })])
    await openMenu(w, 'Chat t1')
    menuItem('Delete this chat').click()
    await settle()
    dialogButton('Delete').click()
    await settle()
    expect(chat.threads.map((t) => t.id)).toEqual(['t1'])
    expect(toast.error).toHaveBeenCalledWith('Something is still running in this chat.')
  })

  it('the_workspace_box_is_for_a_chat_in_a_private_room_and_sends_the_choice', async () => {
    const calls = stubFetch({
      'GET /api/threads/t1/loss': { status: 200, body: loss },
      'GET /api/threads/t1/loss?workspace=true': { status: 200, body: { ...loss, workspace: 'known', workspaceFiles: 5, workspaceBytes: 2048 } },
      'DELETE /api/threads/t1?clearWorkspace=true': { status: 200, body: { threadId: 't1', requestedAt: '2026-11-12T10:00:00Z', completedAt: null } },
    })
    const { w } = mountList([thread('t1', { canDelete: true })], 'Private')
    await openMenu(w, 'Chat t1')
    menuItem('Delete this chat').click()
    await settle()
    dialog()!.querySelector<HTMLElement>('button[role="checkbox"]')!.click()
    await settle()
    expect(calls).toContain('GET /api/threads/t1/loss?workspace=true')
    expect(dialog()!.textContent).toContain('The workspace has 5 files (2 KB).')
    dialogButton('Delete').click()
    await settle()
    expect(calls).toContain('DELETE /api/threads/t1?clearWorkspace=true')
  })

  it('a_chat_in_a_shared_room_has_no_workspace_box', async () => {
    stubFetch({ 'GET /api/threads/t1/loss': { status: 200, body: loss } })
    const { w } = mountList([thread('t1', { canDelete: true })], 'Shared')
    await openMenu(w, 'Chat t1')
    menuItem('Delete this chat').click()
    await settle()
    expect(dialog()!.querySelector('button[role="checkbox"]')).toBeNull()
  })

  it('a_hidden_chat_shows_under_hidden_with_unhide', async () => {
    const calls = stubFetch({
      'GET /api/rooms/r1/threads?hidden=true': { status: 200, body: [thread('h1', { title: 'Quiet one' })] },
      'DELETE /api/threads/h1/hidden': { status: 204 },
      'GET /api/rooms/r1/threads': { status: 200, body: [thread('t1'), thread('h1', { title: 'Quiet one' })] },
    })
    const { w, chat } = mountList([thread('t1')])
    expect(w.text()).not.toContain('Quiet one')
    expect(calls).toEqual([])

    await w.findAll('button').find((b) => b.text() === 'Hidden')!.trigger('click')
    await settle()
    expect(calls).toContain('GET /api/rooms/r1/threads?hidden=true')
    expect(w.text()).toContain('Quiet one')
    // The ordinary chats are not listed under Hidden.
    expect(w.text()).not.toContain('Chat t1')
    const unhide = w.findAll('button').find((b) => b.text() === 'Unhide')!
    await unhide.trigger('click')
    await settle()

    expect(calls).toContain('DELETE /api/threads/h1/hidden')
    expect(chat.threads.map((t) => t.id)).toEqual(['t1', 'h1'])
    await w.findAll('button').find((b) => b.text() === 'Conversations')!.trigger('click')
    expect(w.text()).toContain('Quiet one')
  })
})
