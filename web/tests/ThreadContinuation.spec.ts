import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import ChatMenu from '@/features/chat/components/ChatMenu.vue'
import ThreadContinuationBanner from '@/features/chat/components/ThreadContinuationBanner.vue'
import { useChat } from '@/features/chat/store'
import type { Thread } from '@/features/chat/types'
import { openedMenu, queryPlugin, testQueryClient } from './helpers'

const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

const makeThread = (id: string, over: Partial<Thread> = {}): Thread => ({
  id,
  title: `Chat ${id}`,
  startedAt: '2026-12-29T10:00:00Z',
  listening: [],
  canDelete: false,
  ...over,
})

const wrappers: VueWrapper[] = []

beforeEach(() => {
  localStorage.clear()
  vi.spyOn(toast, 'error').mockImplementation(() => '')
  vi.spyOn(toast, 'success').mockImplementation(() => '')
})

afterEach(() => {
  while (wrappers.length) wrappers.pop()!.unmount()
  document.body.innerHTML = ''
  localStorage.clear()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('ThreadContinuationBanner', () => {
  it('renders_clickable_parent_and_child_links_when_threads_exist', async () => {
    const parent = makeThread('t-parent', { title: 'Original thread' })
    const current = makeThread('t-cur', {
      title: 'Original thread (cont.)',
      continuedFromThreadId: 't-parent',
      continuedFromTitle: 'Original thread',
      continuedToThreadId: 't-child',
      continuedToTitle: 'Original thread (cont. 2)',
    })
    const child = makeThread('t-child', { title: 'Original thread (cont. 2)' })

    const w = mount(ThreadContinuationBanner, {
      props: { thread: current, roomArchived: false, threads: [parent, current, child] },
    })
    wrappers.push(w)

    const fromBanner = w.get('[data-continued-from-banner]')
    expect(fromBanner.text()).toContain('Continued from')
    await fromBanner.get('button').trigger('click')

    const toBanner = w.get('[data-continued-to-banner]')
    expect(toBanner.text()).toContain('Continued in')
    await toBanner.get('button').trigger('click')

    expect(w.emitted('selectThread')).toEqual([['t-parent'], ['t-child']])
  })

  it('renders_muted_titles_when_linked_threads_are_deleted_or_missing', () => {
    const current = makeThread('t-cur', {
      continuedFromThreadId: 't-gone-parent',
      continuedFromTitle: 'Deleted parent',
      continuedToThreadId: 't-gone-child',
      continuedToTitle: 'Deleted child',
    })

    const w = mount(ThreadContinuationBanner, {
      props: { thread: current, roomArchived: false, threads: [current] },
    })
    wrappers.push(w)

    const fromBanner = w.get('[data-continued-from-banner]')
    expect(fromBanner.text()).toContain('Deleted parent')
    expect(fromBanner.find('button').exists()).toBe(false)

    const toBanner = w.get('[data-continued-to-banner]')
    expect(toBanner.text()).toContain('Deleted child')
    expect(toBanner.find('button').exists()).toBe(false)
  })

  it('shows_suggestion_banner_at_compaction_count_2_and_persists_dismiss_per_thread', async () => {
    const t1 = makeThread('t1', { compactionCount: 2 })
    const t2 = makeThread('t2', { compactionCount: 3 })

    const w = mount(ThreadContinuationBanner, {
      props: { thread: t1, roomArchived: false, threads: [t1, t2] },
    })
    wrappers.push(w)

    const suggestion = w.get('[data-continue-suggestion-banner]')
    expect(suggestion.text()).toContain('Long thread — start a fresh linked thread to keep history fast.')

    await w.get('[data-continue-thread-banner]').trigger('click')
    expect(w.emitted('continueThread')).toHaveLength(1)

    // Dismissing hides it for t1, persists to localStorage, and still shows for t2.
    await w.get('[data-dismiss-continue-suggestion]').trigger('click')
    expect(w.find('[data-continue-suggestion-banner]').exists()).toBe(false)

    await w.setProps({ thread: t2 })
    expect(w.find('[data-continue-suggestion-banner]').exists()).toBe(true)

    // Remounting for t1 stays dismissed via localStorage.
    const remounted = mount(ThreadContinuationBanner, {
      props: { thread: t1, roomArchived: false, threads: [t1, t2] },
    })
    wrappers.push(remounted)
    expect(remounted.find('[data-continue-suggestion-banner]').exists()).toBe(false)
  })

  it('hides_suggestion_banner_when_below_threshold_main_already_continued_or_archived', async () => {
    const t = makeThread('t1', { compactionCount: 1 })
    const w = mount(ThreadContinuationBanner, {
      props: { thread: t, roomArchived: false, threads: [t] },
    })
    wrappers.push(w)
    expect(w.find('[data-continue-suggestion-banner]').exists()).toBe(false)

    await w.setProps({ thread: makeThread('t1', { compactionCount: 3, isMain: true }) })
    expect(w.find('[data-continue-suggestion-banner]').exists()).toBe(false)

    await w.setProps({ thread: makeThread('t1', { compactionCount: 3, continuedToThreadId: 't2' }) })
    expect(w.find('[data-continue-suggestion-banner]').exists()).toBe(false)

    await w.setProps({ thread: makeThread('t1', { compactionCount: 3 }), roomArchived: true })
    expect(w.find('[data-continue-suggestion-banner]').exists()).toBe(false)
  })
})

describe('ChatMenu continue in new thread', () => {
  it('calls_continue_api_reloads_threads_and_selects_new_thread', async () => {
    const calls: string[] = []
    const t1 = makeThread('t1', { title: 'Long thread' })
    const t2 = makeThread('t2', { title: 'Long thread (cont.)', continuedFromThreadId: 't1', continuedFromTitle: 'Long thread' })

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}${url.search}`
      calls.push(key)
      if (key === 'POST /api/threads/t1/continue') {
        return new Response(
          JSON.stringify({ threadId: 't2', title: 'Long thread (cont.)', continuedFromThreadId: 't1', carriedSummary: true }),
          { status: 201, headers: { 'Content-Type': 'application/json' } },
        )
      }
      if (key === 'GET /api/rooms/r1/threads') {
        return new Response(
          JSON.stringify([{ ...t1, continuedToThreadId: 't2', continuedToTitle: 'Long thread (cont.)' }, t2]),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      throw new Error(`unexpected fetch: ${key}`)
    }))

    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.rooms = [{ id: 'r1', kind: 'Shared', name: 'Team', agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [t1]
    const selectSpy = vi.spyOn(chat, 'selectThread').mockResolvedValue(undefined)

    const w = mount(ChatMenu, {
      props: { thread: t1 },
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    wrappers.push(w)

    const trigger = w.get('button[aria-label="Actions for Long thread"]')
    const menu = await openedMenu(async () => {
      await trigger.trigger('click')
      await flushPromises()
    })

    const item = menu.querySelector<HTMLElement>('[data-continue-thread]')
    expect(item).not.toBeNull()
    item!.click()
    await flushPromises()

    expect(calls).toEqual(['POST /api/threads/t1/continue', 'GET /api/rooms/r1/threads'])
    expect(chat.threads.map((t) => t.id)).toContain('t2')
    expect(selectSpy).toHaveBeenCalledWith('t2')
    expect(toast.success).toHaveBeenCalledWith('Continued in a fresh thread with summary.')
  })

  it('hides_continue_menu_item_for_main_thread', async () => {
    const main = makeThread('t-main', { title: 'Team', isMain: true })
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.rooms = [{ id: 'r1', kind: 'Shared', name: 'Team', agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
    chat.currentRoomId = 'r1'
    chat.threads = [main]

    const w = mount(ChatMenu, {
      props: { thread: main },
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    wrappers.push(w)

    const trigger = w.get('button[aria-label="Actions for Team"]')
    const menu = await openedMenu(async () => {
      await trigger.trigger('click')
      await flushPromises()
    })

    expect(menu.querySelector('[data-continue-thread]')).toBeNull()
  })

  it('does_not_steal_navigation_when_user_switches_thread_mid_request', async () => {
    let releaseContinue!: () => void
    const continueGate = new Promise<void>((resolve) => { releaseContinue = resolve })
    const t1 = makeThread('t1', { title: 'Long thread' })
    const tOther = makeThread('t-other', { title: 'Other thread' })
    const t2 = makeThread('t2', { title: 'Long thread (cont.)' })

    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}${url.search}`
      if (key === 'POST /api/threads/t1/continue') {
        await continueGate
        return new Response(
          JSON.stringify({ threadId: 't2', title: 'Long thread (cont.)', continuedFromThreadId: 't1', carriedSummary: false }),
          { status: 201, headers: { 'Content-Type': 'application/json' } },
        )
      }
      if (key === 'GET /api/rooms/r1/threads') {
        return new Response(JSON.stringify([t1, tOther, t2]), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      throw new Error(`unexpected fetch: ${key}`)
    }))

    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.rooms = [{ id: 'r1', kind: 'Shared', name: 'Team', agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'
    chat.threads = [t1, tOther]
    const selectSpy = vi.spyOn(chat, 'selectThread').mockResolvedValue(undefined)

    const w = mount(ChatMenu, {
      props: { thread: t1 },
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    wrappers.push(w)

    const trigger = w.get('button[aria-label="Actions for Long thread"]')
    const menu = await openedMenu(async () => {
      await trigger.trigger('click')
      await flushPromises()
    })

    menu.querySelector<HTMLElement>('[data-continue-thread]')!.click()
    await flushPromises()

    // User switches to t-other before the continue request resolves.
    chat.currentThreadId = 't-other'
    releaseContinue()
    await flushPromises()

    expect(selectSpy).not.toHaveBeenCalled()
    expect(toast.success).toHaveBeenCalledWith('Continued in a fresh thread.')
  })
})
