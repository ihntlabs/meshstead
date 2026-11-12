import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import WorkspaceUndo from '@/features/chat/components/WorkspaceUndo.vue'
import { useChat } from '@/features/chat/store'
import { flush, stubApi } from './helpers'

const cp = (over: Partial<Record<string, unknown>> = {}) => ({
  turnId: 'u1',
  agent: 'jules',
  createdAt: '2026-11-10T12:15:00Z',
  undone: false,
  canUndo: true,
  canRedo: false,
  alsoUndoes: [] as unknown[],
  whyNot: null,
  ...over,
})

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
    for (const list of [[], [cp({ undone: true, canRedo: false })], [cp({ canUndo: false })]]) {
      const { wrapper } = mountWith(list)
      expect(wrapper.find('[data-undo]').exists()).toBe(false)
      expect(wrapper.find('[data-undo-blocked]').exists()).toBe(false)
      expect(wrapper.find('[data-redo]').exists()).toBe(false)
    }
  })

  it('shows_the_newest_undoable_checkpoint', () => {
    // Newest first: the top entry is the one a reader would undo next.
    const { wrapper } = mountWith([cp({ turnId: 'u2', agent: 'jules' }), cp({ turnId: 'u1', agent: 'sam' })])
    const line = wrapper.get('[data-undo]')
    expect(line.text()).toContain('Jules changed files here at')
    expect(line.text()).not.toContain('Sam')
  })

  it('asks_before_undoing', async () => {
    const { wrapper } = mountWith([cp()])
    expect(wrapper.find('[data-undo-confirm]').exists()).toBe(false)
    expect(wrapper.get('[data-undo]').text()).toContain('Jules changed files here at')

    await button(wrapper, 'Undo').trigger('click')

    const confirm = wrapper.get('[data-undo-confirm]')
    expect(confirm.text()).toContain('Put the files back the way they were before that reply?')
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

    await button(wrapper, 'Keep').trigger('click')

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
})
