import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import TurnChecklist from '@/features/chat/components/TurnChecklist.vue'
import { useChat } from '@/features/chat/store'
import type { ChecklistItem } from '@/features/chat/types'
import { stubApi } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

const sampleTasks: ChecklistItem[] = [
  { id: '1', title: 'Inspect backend handlers', status: 'done' },
  { id: '2', title: 'Build TurnChecklist.vue', status: 'in_progress' },
  { id: '3', title: 'Run verification suite', status: 'pending' },
]

describe('TurnChecklist', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('renders nothing when tasks list is empty', () => {
    const wrapper = mount(TurnChecklist, { props: { tasks: [] } })
    expect(wrapper.find('[data-turn-checklist]').exists()).toBe(false)
  })

  it('renders tasks, statuses, count badge, and progress bar', () => {
    const wrapper = mount(TurnChecklist, {
      props: { tasks: sampleTasks, agentName: 'Jules' },
    })

    expect(wrapper.find('[data-turn-checklist]').exists()).toBe(true)
    expect(wrapper.get('[data-checklist-header]').text()).toBe("Jules's checklist")
    expect(wrapper.get('[data-checklist-count]').text()).toBe('1/3')

    const progress = wrapper.get('[role="progressbar"]')
    expect(progress.attributes('aria-valuenow')).toBe('1')
    expect(progress.attributes('aria-valuemax')).toBe('3')
    expect(wrapper.get('[data-checklist-progress-bar]').attributes('style')).toContain('width: 33%')

    const items = wrapper.findAll('[data-checklist-item]')
    expect(items).toHaveLength(3)
    expect(items[0]!.attributes('data-task-status')).toBe('done')
    expect(items[0]!.text()).toContain('Inspect backend handlers')
    expect(items[1]!.attributes('data-task-status')).toBe('in_progress')
    expect(items[1]!.text()).toContain('Build TurnChecklist.vue')
    expect(items[2]!.attributes('data-task-status')).toBe('pending')
    expect(items[2]!.text()).toContain('Run verification suite')
  })

  it('collapses and expands while highlighting the active task in collapsed header', async () => {
    const wrapper = mount(TurnChecklist, {
      props: { tasks: sampleTasks, agentName: 'Jules' },
    })

    const toggle = wrapper.get('[data-checklist-toggle]')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    expect(wrapper.find('[data-checklist-items]').exists()).toBe(true)

    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.find('[data-checklist-items]').exists()).toBe(false)
    expect(wrapper.get('[data-checklist-header]').text()).toBe('Build TurnChecklist.vue')

    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    expect(wrapper.find('[data-checklist-items]').exists()).toBe(true)
  })

  it('displays completion state when every task is done', () => {
    const allDone: ChecklistItem[] = [
      { id: '1', title: 'Step A', status: 'done' },
      { id: '2', title: 'Step B', status: 'done' },
    ]
    const wrapper = mount(TurnChecklist, {
      props: { tasks: allDone, agentName: 'Jules' },
    })

    expect(wrapper.get('[data-checklist-header]').text()).toBe('Jules finished all tasks')
    expect(wrapper.get('[data-checklist-count]').text()).toBe('2/2')
    expect(wrapper.get('[data-checklist-progress-bar]').attributes('style')).toContain('width: 100%')
  })

  it('updates and clears active checklists in chat store from SignalR events', () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.currentThreadId = 'thread-1'

    // Ignores events for other threads
    chat.onTurnChecklistUpdated({
      threadId: 'thread-other',
      turnId: 'turn-1',
      agent: 'jules',
      tasks: sampleTasks,
    })
    expect(chat.activeChecklists).toHaveLength(0)

    // Records live checklist for active thread
    chat.onTurnChecklistUpdated({
      threadId: 'thread-1',
      turnId: 'turn-1',
      agent: 'jules',
      tasks: sampleTasks,
    })
    expect(chat.activeChecklists).toHaveLength(1)
    expect(chat.activeChecklists[0]!.tasks).toHaveLength(3)

    // Empty tasks clears the checklist
    chat.onTurnChecklistUpdated({
      threadId: 'thread-1',
      turnId: 'turn-1',
      agent: 'jules',
      tasks: [],
    })
    expect(chat.activeChecklists).toHaveLength(0)

    // Re-adds then clears automatically on turnCompleted
    chat.onTurnChecklistUpdated({
      threadId: 'thread-1',
      turnId: 'turn-2',
      agent: 'jules',
      tasks: sampleTasks,
    })
    expect(chat.activeChecklists).toHaveLength(1)
    chat.onTurnCompleted({ turnId: 'turn-2' })
    expect(chat.activeChecklists).toHaveLength(0)

    // Out-of-order late event arriving after turn completion must not resurrect a zombie checklist
    chat.onTurnChecklistUpdated({
      threadId: 'thread-1',
      turnId: 'turn-2',
      agent: 'jules',
      tasks: sampleTasks,
    })
    expect(chat.activeChecklists).toHaveLength(0)
  })

  it('reconciles stale and cleared checklists on reconnect reload', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.currentThreadId = 'thread-1'

    // Seed two checklists directly (no typing bubble for turn-gone, active bubble for turn-cleared)
    const now = Date.now()
    chat.turnChecklists = {
      'turn-gone': { turnId: 'turn-gone', agent: 'jules', tasks: sampleTasks, arrivedAt: now - 5_000 },
      'turn-cleared': { turnId: 'turn-cleared', agent: 'jules', tasks: sampleTasks, arrivedAt: now - 5_000 },
    }
    expect(chat.activeChecklists).toHaveLength(2)

    stubApi({
      'GET /api/threads/thread-1/messages': { status: 200, body: [] },
      'GET /api/threads/thread-1/approvals': { status: 200, body: [] },
      'GET /api/threads/thread-1/vault-requests': { status: 200, body: [] },
      'GET /api/threads/thread-1/mcp-elicitations': { status: 200, body: [] },
      'GET /api/threads/thread-1/turns/running': {
        status: 200,
        body: [
          // turn-gone is absent (ended during disconnect); turn-cleared is still running but cleared its checklist; turn-live has an active checklist
          { turnId: 'turn-cleared', agent: 'jules', listening: false, startedAt: new Date(now - 10_000).toISOString(), step: 2, tool: null },
          { turnId: 'turn-live', agent: 'jules', listening: false, startedAt: new Date(now - 3_000).toISOString(), step: 1, tool: 'scratchpad', checklist: sampleTasks },
        ],
      },
      'GET /api/threads/thread-1/files': { status: 200, body: [] },
      'GET /api/threads/thread-1/previews': { status: 200, body: [] },
      'GET /api/threads/thread-1/citations': { status: 200, body: [] },
      'GET /api/threads/thread-1/checkpoints': { status: 200, body: [] },
      'GET /api/threads/thread-1/activity': { status: 200, body: { threadId: 'thread-1', subagentRuns: [], processes: [] } },
    })

    await chat.openThread('thread-1', true)

    expect(chat.activeChecklists).toHaveLength(1)
    expect(chat.activeChecklists[0]!.turnId).toBe('turn-live')
    expect(chat.activeChecklists[0]!.tasks).toEqual(sampleTasks)
  })
})
