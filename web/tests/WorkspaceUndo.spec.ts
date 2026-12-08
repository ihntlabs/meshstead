import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import WorkspaceUndo from '@/features/chat/components/WorkspaceUndo.vue'
import { useChat } from '@/features/chat/store'
import { clockTime } from '@/shared/lib/time'
import { flush, stubApi, stubApiDeferred } from './helpers'

const cp = (over: Partial<Record<string, unknown>> = {}) => ({
  turnId: 'u1',
  agent: 'jules',
  createdAt: '2026-11-10T12:15:00Z',
  undone: false,
  canUndo: true,
  canRedo: false,
  alsoUndoes: [] as unknown[],
  whyNot: null,
  changedFiles: true,
  changes: [] as unknown[],
  changeCount: 0,
  ...over,
})

/** One change entry, added by default. */
const ch = (path: string, kind = 'Added', size: number | null = 3) => ({ path, size, kind })

function mountWith(checkpoints: unknown[]) {
  const pinia = createPinia()
  setActivePinia(pinia)
  const chat = useChat()
  chat.currentThreadId = 't1'
  chat.agents = [{ id: 'jules', displayName: 'Jules' }, { id: 'sam', displayName: 'Sam' }]
  chat.checkpoints = checkpoints as never
  const wrapper = mount(WorkspaceUndo, { global: { plugins: [pinia] } })
  return { chat, wrapper }
}

const button = (wrapper: ReturnType<typeof mount>, text: string) => {
  const found = wrapper.findAll('button').find((b) => b.text() === text)
  if (!found) throw new Error(`no button "${text}"`)
  return found
}

describe('WorkspaceUndo', () => {
  beforeEach(() => setActivePinia(createPinia()))
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('shows_nothing_without_an_undoable_checkpoint', () => {
    for (const list of [[], [cp({ undone: true, canRedo: false })], [cp({ canUndo: false })], [cp({ canUndo: false, changeCount: 0 })]]) {
      const { wrapper } = mountWith(list)
      expect(wrapper.find('[data-undo]').exists()).toBe(false)
      expect(wrapper.find('[data-undo-blocked]').exists()).toBe(false)
      expect(wrapper.find('[data-redo]').exists()).toBe(false)
      expect(wrapper.find('[data-changed]').exists()).toBe(false)
    }
  })

  it('a_turn_with_no_undo_point_shows_its_changes_with_no_undo_button', () => {
    // A microVM-style turn: the files changed, but there is no undo point. The card names what changed; no Undo is offered.
    const { wrapper } = mountWith([cp({ canUndo: false, changeCount: 3, changes: [ch('notes.md'), ch('src/a.ts'), ch('b.txt', 'Modified', 9)] })])
    const line = wrapper.get('[data-changed]')
    expect(line.text()).toBe(`Jules changed 3 files: notes.md, src/a.ts and 1 more here at ${clockTime('2026-11-10T12:15:00Z')}.`)
    expect(wrapper.findAll('button')).toHaveLength(0)
    // One file: no list arithmetic. Two: joined with "and".
    expect(mountWith([cp({ canUndo: false, changeCount: 1, changes: [ch('notes.md')] })]).wrapper.get('[data-changed]').text())
      .toContain('Jules changed 1 file: notes.md here at')
    expect(mountWith([cp({ canUndo: false, changeCount: 2, changes: [ch('a.txt'), ch('b.txt')] })]).wrapper.get('[data-changed]').text())
      .toContain('Jules changed 2 files: a.txt and b.txt here at')
  })

  it('an_undoable_card_names_its_changes_and_keeps_its_button', () => {
    const { wrapper } = mountWith([cp({ changeCount: 4, changes: [ch('notes.md'), ch('src/a.ts'), ch('b.txt'), ch('c.txt')] })])
    const line = wrapper.get('[data-undo]')
    expect(line.text()).toContain(`Jules changed 4 files: notes.md, src/a.ts and 2 more here at ${clockTime('2026-11-10T12:15:00Z')}.`)
    expect(line.text()).toContain('Undo')
    // A measured turn the viewer may not read (taint): the generic line, and the button.
    const hidden = mountWith([cp({ changeCount: 0, changes: [] })]).wrapper
    expect(hidden.get('[data-undo]').text()).toContain('Jules changed files here at')
  })

  it('an_undoable_unmeasured_checkpoint_keeps_its_ran_commands_card_and_button', () => {
    // Nothing was measured: no informative card appears, and the undoable "ran commands" card is as it was.
    const { wrapper } = mountWith([cp({ changedFiles: false, canUndo: true })])
    const line = wrapper.get('[data-undo]')
    expect(line.text()).toContain(`Jules ran commands here at ${clockTime('2026-11-10T12:15:00Z')}.`)
    expect(wrapper.find('[data-changed]').exists()).toBe(false)
    expect(line.text()).toContain('Undo')
    // Not undoable and unmeasured: no card at all.
    const none = mountWith([cp({ changedFiles: false, canUndo: false })]).wrapper
    expect(none.find('[data-undo]').exists()).toBe(false)
    expect(none.find('[data-changed]').exists()).toBe(false)
  })

  it('shows_the_newest_undoable_checkpoint', () => {
    // Newest first: the top entry is the one a reader would undo next.
    const { wrapper } = mountWith([cp({ turnId: 'u2', agent: 'jules' }), cp({ turnId: 'u1', agent: 'sam' })])
    const line = wrapper.get('[data-undo]')
    expect(line.text()).toContain('Jules changed files here at')
    expect(line.text()).not.toContain('Sam')
  })

  it('says_only_that_commands_ran_when_no_one_measured_a_change', () => {
    // The sandbox could not say whether the files changed (or is from before it could): claim no more than was seen.
    const { wrapper } = mountWith([cp({ changedFiles: false })])
    const line = wrapper.get('[data-undo]')
    expect(line.text()).toContain(`Jules ran commands here at ${clockTime('2026-11-10T12:15:00Z')}.`)
    expect(line.text()).not.toContain('changed files')
    // Control: measured as changed, it says so.
    expect(mountWith([cp({ changedFiles: true })]).wrapper.get('[data-undo]').text()).toContain('Jules changed files here at')
  })

  it('asks_before_undoing', async () => {
    const { wrapper } = mountWith([cp()])
    expect(wrapper.find('[data-undo-confirm]').exists()).toBe(false)
    expect(wrapper.get('[data-undo]').text()).toContain('Jules changed files here at')

    await button(wrapper, 'Undo').trigger('click')

    const confirm = wrapper.get('[data-undo-confirm]')
    expect(confirm.text()).toContain('Revert file changes from this reply?')
  })

  it('names_the_later_turns_an_undo_would_take_with_it', async () => {
    const { wrapper } = mountWith([
      cp({
        alsoUndoes: [
          { turnId: 'x1', person: 'Jeff', agent: 'sam', createdAt: '2026-11-10T13:00:00Z' },
          { turnId: 'x2', person: 'Ada', agent: 'jules', createdAt: '2026-11-10T14:00:00Z' },
        ],
      }),
    ])

    await button(wrapper, 'Undo').trigger('click')

    const also = wrapper.get('[data-also-undoes]')
    expect(also.text()).toContain('This also undoes later changes:')
    expect(also.text()).toContain('Jeff with Sam')
    expect(also.text()).toContain('Ada with Jules')
  })

  it('says_why_when_someone_elses_turns_are_in_the_way_and_offers_no_button', () => {
    const why = 'This would also undo changes Jeff asked for later. An admin in this room can undo it, or they can undo theirs first.'
    const { wrapper } = mountWith([cp({ canUndo: false, whyNot: why })])
    const blocked = wrapper.get('[data-undo-blocked]')
    expect(blocked.text()).toBe(why)
    expect(wrapper.findAll('button')).toHaveLength(0)
  })

  it('offers_redo_after_an_undo_and_calls_the_api_at_once', async () => {
    const { calls } = stubApi({
      'POST /api/threads/t1/checkpoints/u1/redo': { status: 204 },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
    })
    const { wrapper } = mountWith([cp({ undone: true, canRedo: true })])
    expect(wrapper.find('[data-undo-confirm]').exists()).toBe(false)
    const redo = wrapper.get('[data-redo]')
    expect(redo.text()).toContain('The file changes from')
    expect(redo.text()).toContain('were undone.')

    await button(wrapper, 'Redo').trigger('click')
    await flush()

    expect(calls).toContain('POST /api/threads/t1/checkpoints/u1/redo')
  })

  it('keep_closes_the_question_without_calling_the_api', async () => {
    const { chat, wrapper } = mountWith([cp()])
    const undoSpy = vi.spyOn(chat, 'undo').mockResolvedValue(undefined)
    const redoSpy = vi.spyOn(chat, 'redo').mockResolvedValue(undefined)

    await button(wrapper, 'Undo').trigger('click')
    expect(wrapper.find('[data-undo-confirm]').exists()).toBe(true)

    await button(wrapper, 'Cancel').trigger('click')

    expect(wrapper.find('[data-undo-confirm]').exists()).toBe(false)
    expect(undoSpy).not.toHaveBeenCalled()
    expect(redoSpy).not.toHaveBeenCalled()
  })

  it('undo_calls_the_api_and_reloads', async () => {
    const { calls } = stubApi({
      'POST /api/threads/t1/checkpoints/u1/undo': { status: 204 },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
    })
    const { wrapper } = mountWith([cp()])

    await button(wrapper, 'Undo').trigger('click')
    await button(wrapper, 'Undo changes').trigger('click')
    await flush()

    expect(calls).toContain('POST /api/threads/t1/checkpoints/u1/undo')
    expect(calls).toContain('GET /api/threads/t1/checkpoints')
  })

  it('a_failed_undo_shows_its_reason', async () => {
    stubApi({
      'POST /api/threads/t1/checkpoints/u1/undo': { status: 409, body: { title: 'Something is still changing these files.' } },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [] },
    })
    const { wrapper } = mountWith([cp()])

    await button(wrapper, 'Undo').trigger('click')
    await button(wrapper, 'Undo changes').trigger('click')
    await flush()

    expect(wrapper.get('[data-undo-error]').text()).toBe('Something is still changing these files.')
  })

  it('the_undo_redo_and_also_undoes_lines_name_their_times', async () => {
    const at = '2026-11-10T12:15:00Z'
    const later = '2026-11-10T13:40:00Z'
    const { wrapper } = mountWith([cp({ createdAt: at, alsoUndoes: [{ turnId: 'x1', person: 'Jeff', agent: 'sam', createdAt: later }] })])
    expect(wrapper.get('[data-undo] p').text()).toBe(`Jules changed files here at ${clockTime(at)}.`)
    await button(wrapper, 'Undo').trigger('click')
    expect(wrapper.get('[data-also-undoes] li').text()).toBe(`Jeff with Sam, ${clockTime(later)}`)

    const redone = mountWith([cp({ createdAt: at, undone: true, canRedo: true })]).wrapper
    expect(redone.get('[data-redo] p').text()).toBe(`The file changes from ${clockTime(at)} were undone.`)
  })

  it('undo_shows_progress_and_ignores_a_second_tap_while_it_runs', async () => {
    const { calls, release } = stubApiDeferred({ 'GET /api/threads/t1/checkpoints': { status: 200, body: [cp()] } }, 'POST /api/threads/t1/checkpoints/u1/undo')
    const { chat, wrapper } = mountWith([cp()])

    await button(wrapper, 'Undo').trigger('click')
    await button(wrapper, 'Undo changes').trigger('click')
    await flush()
    const pending = button(wrapper, 'Undoing…')
    expect(pending.attributes('disabled')).toBeDefined()
    expect(pending.get('[role="status"]').attributes('aria-label')).toBe('Loading')
    expect(button(wrapper, 'Cancel').attributes('disabled')).toBeDefined()

    await pending.trigger('click')
    await chat.undo(chat.checkpoints[0]!) // a second tap that slips past the disabled button does nothing
    await flush()
    expect(calls.filter((c) => c === 'POST /api/threads/t1/checkpoints/u1/undo')).toHaveLength(1)

    release({ status: 409, body: { title: 'Something is still changing these files.' } })
    await flush()
    await flush()
    expect(button(wrapper, 'Undo').attributes('disabled')).toBeUndefined()
    expect(wrapper.find('[data-undo-confirm]').exists()).toBe(false)
    expect(wrapper.find('[role="status"]').exists()).toBe(false)
  })

  it('redo_shows_progress_and_ignores_a_second_tap_while_it_runs', async () => {
    const { calls, release } = stubApiDeferred({ 'GET /api/threads/t1/checkpoints': { status: 200, body: [cp({ undone: true, canRedo: true })] } }, 'POST /api/threads/t1/checkpoints/u1/redo')
    const { chat, wrapper } = mountWith([cp({ undone: true, canRedo: true })])

    await button(wrapper, 'Redo').trigger('click')
    await flush()
    const pending = button(wrapper, 'Redoing…')
    expect(pending.attributes('disabled')).toBeDefined()
    expect(pending.get('[role="status"]').attributes('aria-label')).toBe('Loading')

    await chat.redo(chat.checkpoints[0]!) // a second tap that slips past the disabled button does nothing
    await flush()
    expect(calls.filter((c) => c === 'POST /api/threads/t1/checkpoints/u1/redo')).toHaveLength(1)

    release({ status: 409, body: { title: 'The files changed since the undo.' } })
    await flush()
    await flush()
    expect(button(wrapper, 'Redo').attributes('disabled')).toBeUndefined()
    expect(wrapper.find('[role="status"]').exists()).toBe(false)
  })

  it('a_failed_redo_shows_its_reason', async () => {
    stubApi({
      'POST /api/threads/t1/checkpoints/u1/redo': { status: 409, body: { title: 'The files changed since the undo.' } },
      'GET /api/threads/t1/checkpoints': { status: 200, body: [cp({ undone: true, canRedo: true })] },
    })
    const { wrapper } = mountWith([cp({ undone: true, canRedo: true })])

    await button(wrapper, 'Redo').trigger('click')
    await flush()
    await flush()

    expect(wrapper.get('[data-undo-error]').text()).toBe('The files changed since the undo.')
  })

  it('opening_or_dismissing_the_question_clears_an_old_error', async () => {
    const { chat, wrapper } = mountWith([cp()])
    chat.undoError = 'Something is still changing these files.'
    await flush()
    await button(wrapper, 'Undo').trigger('click')
    expect(wrapper.find('[data-undo-error]').exists()).toBe(false)

    chat.undoError = 'Something is still changing these files.'
    await flush()
    await button(wrapper, 'Cancel').trigger('click')
    expect(wrapper.find('[data-undo-error]').exists()).toBe(false)
  })

  it('inline_mode_renders_explicit_checkpoint_and_scopes_undo_error_to_acted_instance', async () => {
    stubApi({
      'POST /api/threads/t1/checkpoints/t-1/undo': {
        status: 409,
        body: { title: 'Something is still changing these files.' },
      },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.currentThreadId = 't1'
    chat.agents = [{ id: 'jules', displayName: 'Jules' }]
    const cp1 = cp({ turnId: 't-1', changeCount: 1, changes: [ch('a.ts')] })
    const cp2 = cp({ turnId: 't-2', changeCount: 1, changes: [ch('b.ts')] })

    const w1 = mount(WorkspaceUndo, { props: { checkpoint: cp1 as never, inline: true }, global: { plugins: [pinia] } })
    const w2 = mount(WorkspaceUndo, { props: { checkpoint: cp2 as never, inline: true }, global: { plugins: [pinia] } })

    expect(w1.get('[data-undo]').text()).toContain('Jules changed 1 file: a.ts')
    expect(w2.get('[data-undo]').text()).toContain('Jules changed 1 file: b.ts')

    await button(w1, 'Undo').trigger('click')
    await button(w1, 'Undo changes').trigger('click')
    await flush()
    await flush()

    expect(w1.get('[data-undo-error]').text()).toBe('Something is still changing these files.')
    expect(w2.find('[data-undo-error]').exists()).toBe(false)
  })
})
