import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { describe, expect, it, vi } from 'vitest'
import TurnChecklist from '@/features/chat/components/TurnChecklist.vue'
import { useChat } from '@/features/chat/store'
import type { ChecklistItem } from '@/features/chat/types'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))

const sampleTasks: ChecklistItem[] = [
  { id: '1', title: 'Inspect backend handlers', status: 'done' },
  { id: '2', title: 'Build TurnChecklist.vue', status: 'in_progress' },
  { id: '3', title: 'Run verification suite', status: 'pending' },
]

describe('TurnChecklist', () => {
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
  })
})
