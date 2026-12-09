import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ActivePreviewsWidget from '@/features/chat/components/ActivePreviewsWidget.vue'
import BackgroundProcessPill from '@/features/chat/components/BackgroundProcessPill.vue'
import WorkspacePreviewPanel from '@/features/chat/components/WorkspacePreviewPanel.vue'
import { queryPlugin, testQueryClient } from './helpers'

vi.mock('@/shared/realtime/hub', () => ({
  createHub: () => ({
    start: vi.fn().mockResolvedValue(undefined),
    join: vi.fn().mockResolvedValue(undefined),
    leave: vi.fn().mockResolvedValue(undefined),
    stop: vi.fn().mockResolvedValue(undefined),
  }),
}))

const pushMock = vi.fn().mockResolvedValue(undefined)
vi.mock('vue-router', () => ({
  useRouter: () => ({ push: pushMock }),
}))

const toastMock = vi.hoisted(() => Object.assign(vi.fn(), { info: vi.fn(), error: vi.fn(), success: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast: toastMock }))

describe('Active previews & stop controls', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    pushMock.mockClear()
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url === '/api/previews/active') {
        return new Response(JSON.stringify([]), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }))
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('ActivePreviewsWidget hides when empty and lists/stops active previews when populated', async () => {
    const emptyWrapper = mount(ActivePreviewsWidget, { global: { plugins: [queryPlugin(testQueryClient())] } })
    await flushPromises()
    expect(emptyWrapper.find('[data-active-previews]').exists()).toBe(false)

    const previews = [
      {
        id: 'r1:jules',
        roomId: 'r1',
        roomName: 'General',
        threadId: 't1',
        threadTitle: 'App dev',
        agent: 'jules',
        agentName: 'Jules',
        reference: 'ref1',
        ports: [5173],
      },
      {
        id: 'r2:sam',
        roomId: 'r2',
        roomName: 'Design',
        threadId: 't2',
        threadTitle: 'UI',
        agent: 'sam',
        agentName: 'Sam',
        reference: 'ref2',
        ports: [3000],
      },
    ]

    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url === '/api/previews/active') {
        return new Response(JSON.stringify(previews), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url === '/api/previews/stop') {
        previews.shift()
        return new Response(null, { status: 204 })
      }
      return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json' } })
    })
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mount(ActivePreviewsWidget, { global: { plugins: [queryPlugin(testQueryClient())] } })
    await flushPromises()

    expect(wrapper.find('[data-active-previews-trigger]').text()).toContain('Active previews')
    expect(wrapper.find('[data-active-previews-trigger]').text()).toContain('2')

    await wrapper.find('[data-active-previews-trigger]').trigger('click')
    expect(wrapper.findAll('[data-active-preview-item]')).toHaveLength(2)
    expect(wrapper.find('[data-stop-all-previews]').exists()).toBe(true)

    await wrapper.find('[data-stop-active-preview]').trigger('click')
    await flushPromises()

    expect(fetchMock).toHaveBeenCalledWith('/api/previews/stop', expect.objectContaining({ method: 'POST' }))
    expect(wrapper.findAll('[data-active-preview-item]')).toHaveLength(1)
  })

  it('WorkspacePreviewPanel emits stop when clicking Stop preview server', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ url: 'https://preview.test', port: 5173, path: '/' }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    })))

    const wrapper = mount(WorkspacePreviewPanel, {
      props: {
        open: true,
        threadId: 't1',
        wide: true,
        target: { agent: 'jules', port: 5173, path: '/', title: 'Port 5173' },
      },
    })
    await flushPromises()

    await wrapper.find('[data-preview-stop]').trigger('click')
    expect(wrapper.emitted('stop')).toHaveLength(1)
  })

  it('BackgroundProcessPill renders Stop button only while watching and emits stop(processId)', async () => {
    const running = mount(BackgroundProcessPill, {
      props: {
        process: {
          processId: 'proc-1',
          name: 'vite',
          commandSummary: 'pnpm dev',
          agentId: 'jules',
          agentName: 'Jules',
          status: 'watching',
          exitCode: null,
          pollCount: 1,
          startedAt: '2026-12-08T12:00:00Z',
          completedAt: null,
        },
      },
    })
    await running.find('[data-process-toggle]').trigger('click')
    await running.find('[data-stop-process]').trigger('click')
    expect(running.emitted('stop')).toEqual([['proc-1']])

    const done = mount(BackgroundProcessPill, {
      props: {
        process: {
          processId: 'proc-2',
          name: 'build',
          commandSummary: 'pnpm build',
          agentId: 'jules',
          agentName: 'Jules',
          status: 'completed',
          exitCode: 0,
          pollCount: 0,
          startedAt: '2026-12-08T12:00:00Z',
          completedAt: '2026-12-08T12:01:00Z',
        },
      },
    })
    await done.find('[data-process-toggle]').trigger('click')
    expect(done.find('[data-stop-process]').exists()).toBe(false)
  })
})
