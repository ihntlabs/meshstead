import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import SubagentWorktreeHud from '@/features/chat/components/SubagentWorktreeHud.vue'
import type { SubagentRunActivity } from '@/features/chat/types'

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
    taskSummary: 'Implement feature',
    allowedTools: ['terminal'],
    resultSummary: null,
    failureReason: null,
    inputTokens: 100,
    outputTokens: 50,
    cachedInputTokens: 0,
    createdAt: '2026-12-11T08:00:00Z',
    startedAt: '2026-12-11T08:00:01Z',
    completedAt: null,
    steps: [],
    git: {
      branch: 'meshstead/feat-hud',
      baseBranch: 'dev',
      worktreePath: '.meshstead/worktrees/1234',
      commitsAhead: 2,
      dirtyFiles: 1,
      prUrl: 'https://github.com/org/repo/pull/42',
      prNumber: 42,
      updatedAt: '2026-12-11T08:01:00Z',
    },
    ...overrides,
  }
}

describe('SubagentWorktreeHud', () => {
  it('renders nothing when no runs have git metadata', () => {
    const wrapper = mount(SubagentWorktreeHud, {
      props: {
        runs: [sampleRun({ git: null })],
      },
    })
    mounted.push(wrapper)

    expect(wrapper.find('[data-worktree-hud]').exists()).toBe(false)
  })

  it('renders branch chip, ahead/dirty badges, PR pill, and emits focusRun on tap', async () => {
    const wrapper = mount(SubagentWorktreeHud, {
      props: {
        runs: [sampleRun()],
      },
    })
    mounted.push(wrapper)

    expect(wrapper.find('[data-worktree-hud]').exists()).toBe(true)
    expect(wrapper.text()).toContain('meshstead/feat-hud')
    expect(wrapper.find('[data-worktree-ahead]').text()).toBe('+2')
    expect(wrapper.find('[data-worktree-dirty]').text()).toBe('1 dirty')

    const prLink = wrapper.find('[data-worktree-pr]')
    expect(prLink.exists()).toBe(true)
    expect(prLink.attributes('href')).toBe('https://github.com/org/repo/pull/42')
    expect(prLink.attributes('rel')).toBe('noopener noreferrer')
    expect(prLink.text()).toContain('PR #42')

    await wrapper.find('[data-worktree-focus]').trigger('click')
    expect(wrapper.emitted('focusRun')).toEqual([['run-1']])
  })

  it('rejects non-https PR URLs in the HUD', () => {
    const wrapper = mount(SubagentWorktreeHud, {
      props: {
        runs: [
          sampleRun({
            git: {
              branch: 'meshstead/feat-hud',
              baseBranch: 'dev',
              worktreePath: '.meshstead/worktrees/1234',
              commitsAhead: 0,
              dirtyFiles: 0,
              prUrl: 'javascript:alert(1)',
              prNumber: 1,
              updatedAt: '2026-12-11T08:01:00Z',
            },
          }),
        ],
      },
    })
    mounted.push(wrapper)

    expect(wrapper.find('[data-worktree-pr]').exists()).toBe(false)
  })
})
