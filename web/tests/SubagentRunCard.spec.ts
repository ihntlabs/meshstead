import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import SubagentRunCard from '@/features/chat/components/SubagentRunCard.vue'
import type { SubagentRunActivity } from '@/features/chat/types'
import { flush, stubApi } from './helpers'

const mounted: Array<{ unmount: () => void }> = []

afterEach(() => {
  while (mounted.length) mounted.pop()!.unmount()
})

function sampleRun(overrides: Partial<SubagentRunActivity> = {}): SubagentRunActivity {
  return {
    id: 'run-1',
    parentTurnId: 'turn-1',
    parentSubagentRunId: null,
    parentAgentId: 'jules',
    parentAgentName: 'Jules',
    targetAgentId: 'coder',
    targetAgentName: 'Coder',
    status: 'Running',
    depth: 1,
    maxDepth: 2,
    step: 2,
    maxSteps: 6,
    taskSummary: 'Audit authentication middleware and report gaps.',
    allowedTools: ['read_file', 'search_files'],
    resultSummary: null,
    failureReason: null,
    inputTokens: 120,
    outputTokens: 45,
    cachedInputTokens: 0,
    createdAt: '2026-12-04T10:00:00Z',
    startedAt: '2026-12-04T10:00:02Z',
    completedAt: null,
    canResume: false,
    resumeCount: 0,
    hasPendingCheckpoint: false,
    lastCheckpointAt: null,
    nextRetryAt: null,
    retryReason: null,
    steps: [],
    ...overrides,
  }
}

describe('SubagentRunCard', () => {
  it('renders Paused badge with warning token and touch-accessible Resume button', async () => {
    const api = stubApi({
      'POST /api/threads/thread-1/subagents/run-1/resume': {
        status: 202,
        body: { runId: 'run-1' },
      },
    })

    const wrapper = mount(SubagentRunCard, {
      props: {
        run: sampleRun({
          status: 'Paused',
          canResume: true,
          hasPendingCheckpoint: true,
        }),
        threadId: 'thread-1',
      },
    })
    mounted.push(wrapper)

    expect(wrapper.text()).toContain('Paused')
    expect(wrapper.html()).toContain('text-status-warning')

    const resumeBtn = wrapper.find('[data-subagent-resume]')
    expect(resumeBtn.exists()).toBe(true)
    expect(resumeBtn.classes()).toContain('min-h-8')

    await resumeBtn.trigger('click')
    await flush()

    expect(api.calls).toContain('POST /api/threads/thread-1/subagents/run-1/resume')
    expect(wrapper.emitted('resumed')).toEqual([['run-1']])
  })

  it('renders live Retrying badge when nextRetryAt is in the future', () => {
    const future = new Date(Date.now() + 60_000).toISOString()
    const wrapper = mount(SubagentRunCard, {
      props: {
        run: sampleRun({
          status: 'Running',
          nextRetryAt: future,
          retryReason: 'Rate limited (429)',
        }),
      },
    })
    mounted.push(wrapper)

    const retrying = wrapper.find('[data-subagent-retrying]')
    expect(retrying.exists()).toBe(true)
    expect(retrying.text()).toBe('Retrying')
    expect(retrying.attributes('title')).toBe('Rate limited (429)')
  })

  it('hides Retrying badge when nextRetryAt is in the past', () => {
    const past = new Date(Date.now() - 60_000).toISOString()
    const wrapper = mount(SubagentRunCard, {
      props: {
        run: sampleRun({
          status: 'Running',
          nextRetryAt: past,
          retryReason: 'Rate limited (429)',
        }),
      },
    })
    mounted.push(wrapper)

    expect(wrapper.find('[data-subagent-retrying]').exists()).toBe(false)
  })
})
