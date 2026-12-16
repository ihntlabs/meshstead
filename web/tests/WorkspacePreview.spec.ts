import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import TurnFiles from '@/features/chat/components/TurnFiles.vue'
import WorkspaceFilesPanel from '@/features/chat/components/WorkspaceFilesPanel.vue'
import WorkspacePreviewPanel from '@/features/chat/components/WorkspacePreviewPanel.vue'
import { useChat } from '@/features/chat/store'
import type { PreviewTarget, TurnPart } from '@/features/chat/types'
import { keys } from '@/shared/query/keys'
import { chooseOption, optionsOf, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))

const previewPart = (over: Record<string, unknown> = {}): TurnPart => ({
  threadId: 't1',
  turnId: 'u1',
  seq: 1,
  at: '2026-12-02T20:00:00Z',
  part: {
    partId: 'pv-1',
    kind: 'preview',
    kindVersion: 1,
    callId: 'c1',
    summary: 'Preview: My App (port 5173)',
    data: {
      agent: 'jules',
      port: 5173,
      path: '/app',
      title: 'My App',
      ...over,
    },
  },
})

const workspaces = [{ ref: 'u1', label: 'Jeff', agent: 'jules', lastUsedAt: '2026-12-02T20:00:00Z' }]
const root = { entries: [{ name: 'index.html', kind: 'file', size: 12, changed: false }], cut: false, changesTruncated: false }

afterEach(() => {
  window.localStorage.removeItem('meshstead.previewPanelWidth')
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('Workspace live preview UI', () => {
  it('TurnFiles renders preview cards, respects previewEnabled, and emits inline and new-tab actions', async () => {
    const disabled = mount(TurnFiles, {
      props: { threadId: 't1', parts: [previewPart()], previewEnabled: false },
    })
    const cardDisabled = disabled.get('[data-preview-card]')
    expect(cardDisabled.text()).toContain('My App')
    expect(cardDisabled.text()).toContain(':5173/app')
    expect(cardDisabled.text()).toContain('Preview off')
    expect(disabled.find('[data-open-preview]').exists()).toBe(false)

    const enabled = mount(TurnFiles, {
      props: { threadId: 't1', parts: [previewPart()], previewEnabled: true },
    })
    await enabled.get('[data-open-preview]').trigger('click')
    await enabled.get('[data-open-preview-tab]').trigger('click')

    const emitted = enabled.emitted('openPreview')!
    expect(emitted).toHaveLength(2)
    expect(emitted[0]).toEqual([{ agent: 'jules', port: 5173, path: '/app', title: 'My App' }, false])
    expect(emitted[1]).toEqual([{ agent: 'jules', port: 5173, path: '/app', title: 'My App' }, true])
  })

  it('WorkspaceFilesPanel shows listening port pills and custom port form when preview is enabled', async () => {
    const { calls } = stubApi({
      'GET /api/threads/t1/workspaces': { status: 200, body: workspaces },
      'GET /api/threads/t1/workspaces/u1/files': { status: 200, body: root },
      'GET /api/threads/t1/workspaces/u1/ports': { status: 200, body: { ports: [5173, 8000], running: true } },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const chat = useChat()
    chat.agents = [{ id: 'jules', displayName: 'Jules' }] as never
    const qc = testQueryClient()
    qc.setQueryData(keys.chat.previewConfig(), { enabled: true, wildcard: true })

    const wrapper = mount(WorkspaceFilesPanel, {
      props: { threadId: 't1', wide: true, open: true, refreshKey: 0 },
      global: { plugins: [pinia, queryPlugin(qc)] },
      attachTo: document.body,
    })
    await flushPromises()
    const trigger = wrapper.get('aside').get('[data-workspace-select]').element
    const [workspaceOption] = await optionsOf(trigger)
    await chooseOption(trigger, workspaceOption!.label)
    await flushPromises()

    expect(calls).toContain('GET /api/threads/t1/workspaces/u1/ports')
    expect(wrapper.find('[data-preview-ports]').exists()).toBe(true)

    await wrapper.get('[data-port-pill="5173"]').trigger('click')
    await wrapper.get('[data-port-tab="5173"]').trigger('click')
    await wrapper.get('[data-custom-port]').setValue('3000')
    await wrapper.get('[data-custom-port-open]').trigger('submit')

    const emitted = wrapper.emitted('openPreview')!
    expect(emitted).toHaveLength(3)
    expect(emitted[0]).toEqual([{ reference: 'u1', port: 5173, path: '/', title: 'Port 5173' }, false])
    expect(emitted[1]).toEqual([{ reference: 'u1', port: 5173, path: '/', title: 'Port 5173' }, true])
    expect(emitted[2]).toEqual([{ reference: 'u1', port: 3000, path: '/', title: 'Port 3000' }, false])
    wrapper.unmount()
  })

  it('WorkspacePreviewPanel mints a single-use ticket iframe URL, refreshes on demand, and handles errors', async () => {
    let count = 0
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      if (init?.method === 'POST' && url.pathname === '/api/threads/t1/preview') {
        count++
        return new Response(
          JSON.stringify({ url: `https://abc123.preview.meshstead.test/_meshstead/enter?ticket=t${count}&next=%2F`, port: 5173, path: '/' }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      throw new Error(`unexpected fetch: ${init?.method ?? 'GET'} ${url.pathname}`)
    })
    vi.stubGlobal('fetch', fetchMock)

    const target: PreviewTarget = { agent: 'jules', port: 5173, path: '/', title: 'Vite App' }
    const wrapper = mount(WorkspacePreviewPanel, {
      props: { threadId: 't1', wide: true, open: true, target },
      attachTo: document.body,
    })
    await flushPromises()

    const iframe = wrapper.get('[data-preview-iframe]')
    expect(iframe.attributes('src')).toBe('https://abc123.preview.meshstead.test/_meshstead/enter?ticket=t1&next=%2F')

    await wrapper.get('[data-preview-refresh]').trigger('click')
    await flushPromises()
    expect(wrapper.get('[data-preview-iframe]').attributes('src')).toBe(
      'https://abc123.preview.meshstead.test/_meshstead/enter?ticket=t2&next=%2F',
    )

    await wrapper.get('[data-preview-new-tab]').trigger('click')
    expect(wrapper.emitted('openTab')).toEqual([[target]])

    // Error state shows alert when ticket minting fails.
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify({ title: 'Preview unavailable' }), { status: 503 }))
    await wrapper.get('[data-preview-refresh]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-preview-error]').exists()).toBe(true)
    wrapper.unmount()
  })

  it('WorkspacePreviewPanel resizes via drag and keyboard, clamps, persists to localStorage, and resets on dblclick', async () => {
    stubApi({
      'POST /api/threads/t1/preview': {
        status: 200,
        body: { url: 'https://abc123.preview.meshstead.test/_meshstead/enter?ticket=t1&next=%2F', port: 5173, path: '/' },
      },
    })
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1200 })

    const target: PreviewTarget = { agent: 'jules', port: 5173, path: '/', title: 'Vite App' }
    const wrapper = mount(WorkspacePreviewPanel, {
      props: { threadId: 't1', wide: true, open: true, target },
      attachTo: document.body,
    })
    await flushPromises()

    const panel = wrapper.get('[data-preview-panel]')
    const handle = wrapper.get('[data-preview-resize-handle]')
    const pointer = (type: string, init: MouseEventInit = {}) => new MouseEvent(type, { bubbles: true, cancelable: true, ...init })

    // Drag left by 100px (default fallback width 544 -> 644px); iframe disables pointer events while dragging.
    handle.element.dispatchEvent(pointer('pointerdown', { clientX: 800, button: 0 }))
    await flushPromises()
    expect(wrapper.get('[data-preview-iframe]').classes()).toContain('pointer-events-none')

    window.dispatchEvent(pointer('pointermove', { clientX: 700 }))
    await flushPromises()
    expect((panel.element as HTMLElement).style.width).toBe('644px')

    // Clamp to max width (75% of 1200 = 900px) and min width (320px).
    window.dispatchEvent(pointer('pointermove', { clientX: 100 }))
    await flushPromises()
    expect((panel.element as HTMLElement).style.width).toBe('900px')

    window.dispatchEvent(pointer('pointermove', { clientX: 1200 }))
    await flushPromises()
    expect((panel.element as HTMLElement).style.width).toBe('320px')

    // End drag -> restores pointer events and persists width.
    window.dispatchEvent(pointer('pointerup'))
    await flushPromises()
    expect(wrapper.get('[data-preview-iframe]').classes()).not.toContain('pointer-events-none')
    expect(window.localStorage.getItem('meshstead.previewPanelWidth')).toBe('320')

    // Keyboard ArrowLeft grows by 32px, ArrowRight shrinks back.
    await handle.trigger('keydown', { key: 'ArrowLeft' })
    expect((panel.element as HTMLElement).style.width).toBe('352px')
    expect(window.localStorage.getItem('meshstead.previewPanelWidth')).toBe('352')

    await handle.trigger('keydown', { key: 'ArrowRight' })
    expect((panel.element as HTMLElement).style.width).toBe('320px')

    // Double-click resets custom width and clears persistence.
    await handle.trigger('dblclick')
    expect((panel.element as HTMLElement).style.width).toBe('')
    expect(window.localStorage.getItem('meshstead.previewPanelWidth')).toBeNull()

    wrapper.unmount()
  })
})
