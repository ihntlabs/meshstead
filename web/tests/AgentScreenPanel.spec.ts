import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AgentScreenPanel from '@/features/chat/components/AgentScreenPanel.vue'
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
})
