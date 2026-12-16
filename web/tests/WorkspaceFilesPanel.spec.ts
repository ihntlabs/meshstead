import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import WorkspaceFilesPanel from '@/features/chat/components/WorkspaceFilesPanel.vue'
import { useChat } from '@/features/chat/store'
import { keys } from '@/shared/query/keys'
import { optionsOf, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

const workspaces = [
  { ref: 'u1', label: 'Jeff', agent: 'jules', lastUsedAt: '2026-11-21T10:00:00Z' },
]
const alpha = { ref: 'a1', label: 'Alpha', agent: 'jules', lastUsedAt: '2026-11-21T09:00:00Z' }
const beta = { ref: 'b1', label: 'Beta', agent: 'jules', lastUsedAt: '2026-11-21T09:30:00Z' }

const root = {
  entries: [
    { name: 'notes.md', kind: 'file', size: 15, changed: true },
    { name: 'src', kind: 'dir', size: 0, changed: false },
    { name: 'old.txt', kind: 'file', size: 5, changed: false },
  ],
  cut: false,
  changesTruncated: false,
}
const textFile = { text: 'hello workspace', size: 15, cut: false, binary: false }
const binaryFile = { text: '', size: 42, cut: false, binary: true }

function pointerEvent(type: string, at = 0): Event {
  Element.prototype.hasPointerCapture ??= () => false
  Element.prototype.releasePointerCapture ??= () => {}
  Element.prototype.scrollIntoView ??= () => {}
  const e = new MouseEvent(type, { bubbles: true, cancelable: true, button: 0, clientX: at, clientY: at })
  Object.defineProperty(e, 'pointerType', { value: 'mouse' })
  return e
}

/** Chooses a workspace in the panel's picker by ref. */
async function pickWorkspace(wrapper: ReturnType<typeof mount>, ref: string) {
  const trigger = wrapper.get('aside').get('[data-workspace-select]').element
  const before = new Set(document.querySelectorAll('[role="listbox"]'))
  trigger.dispatchEvent(pointerEvent('pointerdown'))
  await flushPromises()
  const box = [...document.querySelectorAll<HTMLElement>('[role="listbox"]')].find((b) => !before.has(b))
  if (!box) throw new Error('workspace select did not open')
  const option = box.querySelector<HTMLElement>(`[role="option"][data-workspace="${ref}"]`)
  if (!option) throw new Error(`no workspace option "${ref}"`)
  document.dispatchEvent(pointerEvent('pointermove', 50))
  option.dispatchEvent(pointerEvent('pointerdown', 50))
  option.dispatchEvent(pointerEvent('pointerup', 50))
  await flushPromises()
}

/** A desktop panel open on thread t1; pass overrides for phone, closed or another thread. */
function mountPanel(props: Record<string, unknown> = {}) {
  const pinia = createPinia()
  setActivePinia(pinia)
  useChat().agents = [{ id: 'jules', displayName: 'Jules' }] as never
  const qc = testQueryClient()
  qc.setQueryData(keys.chat.previewConfig(), { enabled: false, wildcard: false })
  return mount(WorkspaceFilesPanel, {
    props: { threadId: 't1', wide: true, open: true, refreshKey: 0, ...props },
    global: { plugins: [pinia, queryPlugin(qc)] },
    attachTo: document.body,
  })
}

describe('WorkspaceFilesPanel', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('opening_the_panel_lists_the_threads_workspaces', async () => {
    const { calls } = stubApi({ 'GET /api/threads/t1/workspaces': { status: 200, body: workspaces } })
    const wrapper = mountPanel()
    await flushPromises()

    expect(calls).toContain('GET /api/threads/t1/workspaces')
    const trigger = wrapper.get('aside').get('[data-workspace-select]').element
    const opts = await optionsOf(trigger)
    expect(opts).toHaveLength(1)
    expect(opts[0]!.label).toContain('Jeff')
    expect(opts[0]!.label).toContain('Jules') // the agent's name, not its id
  })

  it('folders_load_only_after_a_workspace_is_chosen', async () => {
    const { calls } = stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': { status: 200, body: root },
    })
    const wrapper = mountPanel()
    await flushPromises()
    expect(calls).not.toContain('GET /api/threads/t1/workspaces/u1/files')

    await pickWorkspace(wrapper, 'u1')
    await flushPromises()

    expect(calls).toContain('GET /api/threads/t1/workspaces/u1/files')
    const tree = wrapper.get('aside').get('[data-tree]')
    expect(tree.text()).toContain('notes.md')
    expect(tree.text()).toContain('src')
  })

  it('a_changed_entry_is_badged_and_an_unchanged_one_is_not', async () => {
    stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': { status: 200, body: root },
    })
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()

    const tree = wrapper.get('aside').get('[data-tree]')
    const changed = tree.find('[data-entry="notes.md"]')
    expect(changed.text()).toContain('Changed')
    expect(tree.find('[data-entry="old.txt"] [data-changed]').exists()).toBe(false)
    expect(changed.find('[data-changed]').exists()).toBe(true)
  })

  it('a_truncated_diff_warns_that_the_badges_may_be_incomplete', async () => {
    stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': {
        status: 200,
        body: { entries: [{ name: 'notes.md', kind: 'file', size: 15, changed: true }], cut: false, changesTruncated: true },
      },
    })
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()

    expect(wrapper.get('aside').get('[data-truncated]').text()).toContain('may be incomplete')
  })

  it('a_complete_diff_has_no_incompleteness_warning', async () => {
    stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': { status: 200, body: root },
    })
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()

    expect(wrapper.get('aside').find('[data-truncated]').exists()).toBe(false)
  })

  it('a_text_file_opens_in_the_preview_with_no_download_or_edit_affordance', async () => {
    stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': { status: 200, body: root },
      'GET /api/threads/t1/workspaces/u1/file': { status: 200, body: textFile },
    })
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()
    await wrapper.get('aside').get('[data-entry="notes.md"]').trigger('click')
    await flushPromises()

    const aside = wrapper.get('aside')
    expect(aside.text()).toContain('hello workspace')
    expect(aside.find('a[download]').exists()).toBe(false)
    expect(aside.find('[contenteditable]').exists()).toBe(false)
    expect(aside.find('textarea').exists()).toBe(false)
    expect(aside.findAll('button').some((b) => /edit/i.test(b.text()))).toBe(false)
  })

  it('a_binary_file_says_so_with_its_size', async () => {
    stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': {
        status: 200,
        body: { entries: [{ name: 'data.bin', kind: 'file', size: 42, changed: false }], cut: false, changesTruncated: false },
      },
      'GET /api/threads/t1/workspaces/u1/file': { status: 200, body: binaryFile },
    })
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()
    await wrapper.get('aside').get('[data-entry="data.bin"]').trigger('click')
    await flushPromises()

    expect(wrapper.get('aside').get('[data-binary]').text()).toBe('Binary file (42 bytes)')
  })

  it('an_empty_folder_says_so', async () => {
    stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': { status: 200, body: { entries: [], cut: false, changesTruncated: false } },
    })
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()

    expect(wrapper.get('aside').get('[data-tree]').text()).toContain('This folder is empty.')
  })

  it('a_cut_folder_says_it_holds_more', async () => {
    stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': { status: 200, body: { entries: root.entries, cut: true, changesTruncated: false } },
    })
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()

    expect(wrapper.get('aside').get('[data-cut]').text()).toContain('contains more items')
  })

  it('a_subfolder_loads_only_when_expanded', async () => {
    const srcFolder = { entries: [{ name: 'a.ts', kind: 'file', size: 100, changed: true }], cut: false, changesTruncated: false }
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      if (url.pathname === '/api/threads/t1/workspaces') return new Response(JSON.stringify(workspaces), { status: 200, headers: { 'Content-Type': 'application/json' } })
      const body = url.searchParams.get('path') === 'src' ? srcFolder : root
      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()
    expect(wrapper.get('aside').get('[data-tree]').text()).not.toContain('a.ts')

    await wrapper.get('aside').get('[data-entry="src"]').trigger('click')
    await flushPromises()

    const tree = wrapper.get('aside').get('[data-tree]')
    expect(tree.text()).toContain('a.ts')
    // Collapsing hides the children again.
    await wrapper.get('aside').get('[data-entry="src"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('aside').get('[data-tree]').text()).not.toContain('a.ts')
  })

  it('a_workspaces_failure_says_so_and_recovers_on_retry', async () => {
    let attempts = 0
    vi.stubGlobal('fetch', vi.fn(async () => {
      attempts++
      return new Response(JSON.stringify(workspaces), {
        status: attempts === 1 ? 500 : 200,
        headers: { 'Content-Type': 'application/json' },
      })
    }))
    const wrapper = mountPanel()
    await flushPromises()
    const aside = () => wrapper.get('aside')
    expect(aside().get('[data-error]').text()).toContain("Couldn't load the workspaces.")
    expect(aside().find('[data-workspace-select]').exists()).toBe(false)

    await aside().get('[data-retry]').trigger('click')
    await flushPromises()
    const opts = await optionsOf(aside().get('[data-workspace-select]').element)
    expect(opts.some((o) => o.label.includes('Jeff'))).toBe(true)
  })

  it('a_folder_failure_says_so_in_the_tree', async () => {
    stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': { status: 500, body: { title: 'Server error' } },
    })
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()

    expect(wrapper.get('aside').get('[data-tree]').text()).toContain("Couldn't load this folder.")
  })

  it('a_file_failure_says_so_instead_of_a_preview', async () => {
    stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': { status: 200, body: root },
      'GET /api/threads/t1/workspaces/u1/file': { status: 404, body: { title: 'Not found' } },
    })
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()
    await wrapper.get('aside').get('[data-entry="notes.md"]').trigger('click')
    await flushPromises()

    const aside = wrapper.get('aside')
    expect(aside.get('[data-file-error]').text()).toContain("Couldn't load this file.")
    expect(aside.text()).not.toContain('hello workspace')
  })

  it('a_late_workspace_answer_after_a_thread_change_is_ignored', async () => {
    const { release } = stubApiDeferred(
      {
        'GET /api/threads/t2/workspaces': { status: 200, body: [] },
      },
      'GET /api/threads/t1/workspaces',
    )
    const wrapper = mountPanel()
    await flushPromises() // t1's workspaces are on their way
    await wrapper.setProps({ threadId: 't2' })
    await flushPromises()
    release({ status: 200, body: workspaces })
    await flushPromises()

    // The old thread's list must not land in the new thread's panel; t2 has no workspaces.
    expect(wrapper.get('aside').find('[data-workspace-select]').exists()).toBe(false)
  })

  it('a_late_folder_answer_after_a_workspace_change_is_ignored', async () => {
    const alphaRoot = { entries: [{ name: 'aaa.txt', kind: 'file', size: 3, changed: false }], cut: false, changesTruncated: false }
    const betaRoot = { entries: [{ name: 'bbb.txt', kind: 'file', size: 3, changed: true }], cut: false, changesTruncated: false }
    const { release } = stubApiDeferred(
      {
        'GET /api/threads/t1/workspaces': { status: 200, body: [alpha, beta] },
        'GET /api/threads/t1/workspaces/b1/files': { status: 200, body: betaRoot },
      },
      'GET /api/threads/t1/workspaces/a1/files',
    )
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'a1') // a1's folder is on its way
    await pickWorkspace(wrapper, 'b1')
    await flushPromises()
    release({ status: 200, body: alphaRoot })
    await flushPromises()

    const tree = wrapper.get('aside').get('[data-tree]')
    expect(tree.text()).toContain('bbb.txt')
    expect(tree.text()).not.toContain('aaa.txt')
  })

  it('a_checkpoints_refresh_keeps_the_open_path_and_applies_the_new_badges_and_content', async () => {
    // The second read of the folder and the file returns CHANGED data: a refresh that discarded or never applied its
    // answers leaves the old badge and the old text, and this row fails.
    const refreshedRoot = {
      entries: [
        { name: 'notes.md', kind: 'file', size: 11, changed: false },
        { name: 'src', kind: 'dir', size: 0, changed: false },
        { name: 'old.txt', kind: 'file', size: 5, changed: true },
      ],
      cut: false,
      changesTruncated: false,
    }
    const refreshedFile = { text: 'one updated', size: 11, cut: false, binary: false }
    const calls: string[] = []
    let folderReads = 0
    let fileReads = 0
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      calls.push(url.pathname)
      let body: unknown = workspaces
      if (url.pathname.endsWith('/files')) body = ++folderReads === 1 ? root : refreshedRoot
      if (url.pathname.endsWith('/file')) body = ++fileReads === 1 ? textFile : refreshedFile
      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()
    await wrapper.get('aside').get('[data-entry="notes.md"]').trigger('click')
    await flushPromises()
    expect(wrapper.get('aside').text()).toContain('hello workspace')
    const workspacesReads = calls.filter((c) => c === '/api/threads/t1/workspaces').length
    expect(folderReads).toBe(1)
    expect(fileReads).toBe(1)

    await wrapper.setProps({ refreshKey: 1 }) // the thread's checkpoints reloaded
    await flushPromises()

    expect(calls.filter((c) => c === '/api/threads/t1/workspaces').length).toBe(workspacesReads + 1)
    expect(folderReads).toBe(2) // the open folder was re-read for fresh badges
    expect(fileReads).toBe(2) // and the open file's content refreshed with it
    // The path is kept and the refreshed data is applied: the badge moved to old.txt, the preview shows the new text.
    const tree = wrapper.get('aside').get('[data-tree]')
    expect(tree.find('[data-entry="notes.md"] [data-changed]').exists()).toBe(false)
    expect(tree.find('[data-entry="old.txt"] [data-changed]').exists()).toBe(true)
    expect(wrapper.get('aside').text()).toContain('one updated')
    expect(wrapper.get('aside').text()).not.toContain('hello workspace')
  })

  it('a_workspace_that_disappears_on_refresh_clears_the_selection', async () => {
    let listed: unknown[] = workspaces
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const body = url.pathname.endsWith('/files') ? root : listed
      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
    const wrapper = mountPanel()
    await flushPromises()
    await pickWorkspace(wrapper, 'u1')
    await flushPromises()
    expect(wrapper.get('aside').find('[data-tree]').exists()).toBe(true)

    listed = [] // the newest measurement has no workspace the caller can see
    await wrapper.setProps({ refreshKey: 1 })
    await flushPromises()

    const aside = wrapper.get('aside')
    expect(aside.text()).toContain('No files have been modified in this thread yet.') // not a stale tree of a gone workspace
    expect(aside.find('[data-workspace-select]').exists()).toBe(false)

    listed = workspaces // readable again: the cleared selection must not come back on its own
    await wrapper.setProps({ refreshKey: 2 })
    await flushPromises()
    expect(aside.find('[data-tree]').exists()).toBe(false)
    expect(aside.get('[data-workspace-select]').text()).toContain('Choose a workspace')
  })

  it('escape_closes_the_desktop_panel_and_focus_returns_to_the_opener', async () => {
    stubApi({ 'GET /api/threads/t1/workspaces': { status: 200, body: workspaces } })
    const trigger = document.createElement('button')
    trigger.textContent = 'Files'
    document.body.appendChild(trigger)
    // ChatPage keeps the panel mounted closed: the opener is whoever has the caret when it OPENS, not at mount.
    const wrapper = mountPanel({ open: false })
    await flushPromises()
    trigger.focus()
    await wrapper.setProps({ open: true })
    await flushPromises()

    // Opening moves the caret into the panel; Escape closes and hands it back to the opener.
    expect(wrapper.get('aside').get('[data-close]').element).toBe(document.activeElement)

    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await flushPromises()
    expect(wrapper.emitted('update:open')?.at(-1)).toEqual([false])
    expect(document.activeElement).toBe(trigger)
    trigger.remove()
  })

  it('on_a_phone_the_panel_is_a_full_width_sheet', async () => {
    stubApi({ 'GET /api/threads/t1/workspaces': { status: 200, body: workspaces } })
    const wrapper = mountPanel({ wide: false })
    await flushPromises()

    const sheet = document.querySelector('[data-slot="sheet-content"]')
    expect(sheet).not.toBeNull()
    // The override must beat SheetContent's own data-[side=right]:w-3/4 / sm:max-w-sm, so it is variant-matched.
    const className = sheet!.className
    expect(className).toContain('data-[side=right]:w-full')
    expect(className).toContain('data-[side=right]:sm:max-w-none')
    const sheetTrigger = sheet!.querySelector('[data-workspace-select]')!
    expect(sheetTrigger).not.toBeNull()
    const opts = await optionsOf(sheetTrigger)
    expect(opts.some((o) => o.label.includes('Jeff'))).toBe(true)
    expect(wrapper.find('aside').exists()).toBe(false)
  })
})

describe('WorkspaceFilesPanel history', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  const a = { ...alpha, group: 'gA' }
  const b = { ...beta, group: 'gB' }
  const point = (turnId: string, over: Record<string, unknown> = {}) => ({
    turnId, agent: 'jules', createdAt: '2026-11-21T09:00:00Z', undone: false, canUndo: true, canRedo: false, alsoUndoes: [],
    otherChanges: 0, whyNot: null, changedFiles: true, changes: [], changeCount: 2, group: 'gA', ...over,
  })
  const newest = point('t3', { createdAt: '2026-11-21T09:20:00Z' })
  const middle = point('t2', { createdAt: '2026-11-21T09:10:00Z' })
  const oldest = point('t1', {
    alsoUndoes: [
      { turnId: 't2', person: 'Amanda', agent: 'jules', createdAt: middle.createdAt },
      { turnId: 't3', person: 'Jeff', agent: 'jules', createdAt: newest.createdAt },
    ],
  })

  async function open(points: unknown[], extra: Record<string, { status: number; body?: unknown }> = {}) {
    const stub = stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: [a, b] },
      'GET /api/threads/t1/workspaces/a1/files': { status: 200, body: root },
      'GET /api/threads/t1/checkpoints': { status: 200, body: points },
      ...extra,
    })
    const wrapper = mountPanel()
    useChat().currentThreadId = 't1'
    await flushPromises()
    await pickWorkspace(wrapper, 'a1')
    await flushPromises()
    return { wrapper, ...stub }
  }

  it('lists_the_picked_workspaces_undo_points_newest_first', async () => {
    const { wrapper, fetchMock } = await open([newest, middle, point('t0', { undone: true, canUndo: false, canRedo: true })])

    const urls = fetchMock.mock.calls.map(([u]) => String(u))
    expect(urls).toContain('/api/threads/t1/checkpoints?group=gA')
    const entries = wrapper.get('aside').findAll('[data-history-entry]')
    expect(entries.map((e) => e.attributes('data-history-entry'))).toEqual(['t3', 't2', 't0'])
    expect(entries[0]!.text()).toContain('Jules')
    expect(entries[0]!.text()).toContain('2 files')
    expect(entries[2]!.text()).toContain('Undone')
    expect(entries[2]!.find('[data-history-redo]').exists()).toBe(true)
    expect(entries[2]!.find('[data-history-undo]').exists()).toBe(false)
  })

  it('undoing_an_older_point_names_the_later_turns_it_takes_and_posts_that_turn', async () => {
    const { wrapper, calls } = await open([newest, middle, oldest], { 'POST /api/threads/t1/checkpoints/t1/undo': { status: 204 } })
    const entry = wrapper.get('aside').get('[data-history-entry="t1"]')

    await entry.get('[data-history-undo]').trigger('click')
    const question = wrapper.get('aside').get('[data-history-confirm]')
    expect(question.text()).toContain('Amanda with Jules')
    expect(question.text()).toContain('Jeff with Jules')
    expect(calls).not.toContain('POST /api/threads/t1/checkpoints/t1/undo')
    await question.get('[data-history-confirm-yes]').trigger('click')
    await flushPromises()

    expect(calls).toContain('POST /api/threads/t1/checkpoints/t1/undo')
  })

  it('a_failed_undo_says_so_in_the_panel', async () => {
    const { wrapper } = await open([newest], { 'POST /api/threads/t1/checkpoints/t3/undo': { status: 409, body: { title: 'Someone changed it since.' } } })

    await wrapper.get('aside').get('[data-history-entry="t3"] [data-history-undo]').trigger('click')
    await wrapper.get('aside').get('[data-history-confirm-yes]').trigger('click')
    await flushPromises()

    expect(wrapper.get('aside').get('[data-history-error]').text()).toBe('Someone changed it since.')
  })

  it('a_new_turn_keeps_the_picked_workspace_and_its_history', async () => {
    const { wrapper, fetchMock } = await open([newest])
    const moved = { ...a, ref: 'a2' }
    fetchMock.mockImplementation(async (input: RequestInfo | URL) => {
      const url = String(input)
      const body = url.endsWith('/workspaces') ? [moved, b] : url.includes('/files') ? root : [newest]
      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
    })

    await wrapper.setProps({ refreshKey: 1 })
    await flushPromises()

    expect(wrapper.get('aside').get('[data-workspace-select]').text()).toContain('Alpha')
    const trigger = wrapper.get('aside').get('[data-workspace-select]').element
    trigger.dispatchEvent(pointerEvent('pointerdown'))
    await flushPromises()
    const selectedOpt = document.querySelector('[role="option"][data-workspace="a2"]')
    expect(selectedOpt?.getAttribute('aria-selected')).toBe('true')
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flushPromises()
    expect(wrapper.get('aside').find('[data-history-entry="t3"]').exists()).toBe(true)
  })

  it('no_undo_points_says_how_they_come', async () => {
    const { wrapper } = await open([])

    expect(wrapper.get('aside').get('[data-history-empty]').text()).toBe(
      'No undo points yet. Snapshots are saved before an agent modifies files (newest 10, retained for 7 days).',
    )
  })
})
