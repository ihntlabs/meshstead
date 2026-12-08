import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AgentScreenPanel from '@/features/chat/components/AgentScreenPanel.vue'
import TurnFiles from '@/features/chat/components/TurnFiles.vue'
import type { TurnPart } from '@/features/chat/types'
import { flush, stubApi } from './helpers'

describe('AgentScreenPanel', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('opens live noVNC screen in view-only mode, toggles Take control, and stops desktop', async () => {
    const requests: Array<{ key: string; body: unknown }> = []
    const { fetchMock } = stubApi({})
    fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const method = (init?.method ?? 'GET').toUpperCase()
      const key = `${method} ${url.pathname}${url.search}`
      const parsedBody = init?.body ? JSON.parse(String(init.body)) : null
      requests.push({ key, body: parsedBody })

      if (method === 'POST' && url.pathname === '/api/threads/t1/screen') {
        const viewOnly = parsedBody?.viewOnly ?? true
        return new Response(
          JSON.stringify({
            url: `https://abc.preview.test/_meshstead/enter?ticket=t&next=${encodeURIComponent(`/vnc.html?autoconnect=1&resize=scale&view_only=${viewOnly ? '1' : '0'}`)}`,
            port: 6080,
            viewOnly,
            agent: 'bill',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      if (method === 'DELETE' && url.pathname === '/api/threads/t1/screen') {
        return new Response(JSON.stringify({ stopped: true, agent: 'bill' }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      }
      throw new Error(`unexpected fetch: ${key}`)
    })

    const wrapper = mount(AgentScreenPanel, {
      props: {
        open: true,
        threadId: 't1',
        wide: true,
        agents: [{ id: 'bill', displayName: 'Bill' }],
        defaultAgent: 'bill',
      },
    })

    await flush()
    await flush()

    expect(requests[0]).toEqual({
      key: 'POST /api/threads/t1/screen',
      body: { agent: 'bill', viewOnly: true },
    })
    const iframe = wrapper.get('[data-agent-screen-frame]')
    expect(iframe.attributes('src')).toContain('view_only%3D1')
    expect(wrapper.find('[data-screen-controlling-pill]').exists()).toBe(false)

    await wrapper.get('[data-screen-control-toggle]').trigger('click')
    await flush()
    await flush()

    expect(requests[1]).toEqual({
      key: 'POST /api/threads/t1/screen',
      body: { agent: 'bill', viewOnly: false },
    })
    expect(wrapper.get('[data-screen-controlling-pill]').text()).toContain('Controlling')
    expect(wrapper.get('[data-agent-screen-frame]').attributes('src')).toContain('view_only%3D0')

    await wrapper.get('[data-screen-stop]').trigger('click')
    await flush()
    expect(requests[2]?.key).toBe('DELETE /api/threads/t1/screen?agent=bill')
  })

  it('renders agent-shared live desktop card in TurnFiles and emits openPreview', async () => {
    const part: TurnPart = {
      threadId: 't1',
      turnId: 'turn1',
      seq: 1,
      at: '2026-12-04T10:00:00Z',
      part: {
        partId: 'pv-1',
        kind: 'preview',
        kindVersion: 1,
        callId: 'c1',
        summary: 'Live Desktop Screen',
        data: { agent: 'bill', port: 6080, path: '/vnc.html?autoconnect=1&resize=scale&view_only=1', title: 'Live Desktop Screen' },
      },
    }

    const wrapper = mount(TurnFiles, {
      props: { threadId: 't1', parts: [part], previewEnabled: true },
    })

    expect(wrapper.text()).toContain('Live Desktop Screen')
    expect(wrapper.text()).toContain('Agent screen')
    const btn = wrapper.get('[data-open-screen-card]')
    expect(btn.text()).toContain('Agent screen')
    await btn.trigger('click')

    const emitted = wrapper.emitted('openPreview')
    expect(emitted).toBeTruthy()
    expect(emitted![0]).toEqual([
      { agent: 'bill', port: 6080, path: '/vnc.html?autoconnect=1&resize=scale&view_only=1', title: 'Live Desktop Screen' },
      false,
    ])
  })

  it('mints a fresh single-use screen ticket when opening in a new tab', async () => {
    const requests: Array<{ key: string; body: unknown }> = []
    let ticketCounter = 0
    const { fetchMock } = stubApi({})
    fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      const method = (init?.method ?? 'GET').toUpperCase()
      const key = `${method} ${url.pathname}${url.search}`
      const parsedBody = init?.body ? JSON.parse(String(init.body)) : null
      requests.push({ key, body: parsedBody })

      if (method === 'POST' && url.pathname === '/api/threads/t1/screen') {
        ticketCounter += 1
        const viewOnly = parsedBody?.viewOnly ?? true
        return new Response(
          JSON.stringify({
            url: `https://slug${ticketCounter}000000.preview.test/_meshstead/enter?ticket=ticket-${ticketCounter}&next=${encodeURIComponent(`/vnc.html?autoconnect=1&resize=scale&view_only=${viewOnly ? '1' : '0'}`)}`,
            port: 6080,
            viewOnly,
            agent: 'bill',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      throw new Error(`unexpected fetch: ${key}`)
    })

    const fakeTab = { opener: window as Window | null, location: { href: '' }, close: vi.fn() }
    const openSpy = vi.fn(() => fakeTab)
    vi.stubGlobal('open', openSpy)

    const wrapper = mount(AgentScreenPanel, {
      props: {
        open: true,
        threadId: 't1',
        wide: true,
        agents: [{ id: 'bill', displayName: 'Bill' }],
        defaultAgent: 'bill',
      },
    })

    await flush()
    await flush()

    expect(wrapper.get('[data-agent-screen-frame]').attributes('src')).toContain('ticket=ticket-1')

    await wrapper.get('button[aria-label="Open screen in new tab"]').trigger('click')
    await flush()
    await flush()

    expect(requests).toHaveLength(2)
    expect(requests[1]).toEqual({
      key: 'POST /api/threads/t1/screen',
      body: { agent: 'bill', viewOnly: true },
    })
    expect(openSpy).toHaveBeenCalledWith('', '_blank')
    expect(fakeTab.opener).toBeNull()
    expect(fakeTab.location.href).toContain('ticket=ticket-2')
    expect(fakeTab.location.href).not.toContain('ticket=ticket-1')
  })
})
