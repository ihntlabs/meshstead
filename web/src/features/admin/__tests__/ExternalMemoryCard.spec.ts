import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import ExternalMemoryCard from '../components/ExternalMemoryCard.vue'

vi.mock('vue-sonner', () => ({
  toast: {
    info: vi.fn(),
    success: vi.fn(),
    error: vi.fn(),
  },
}))

describe('ExternalMemoryCard', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders isolation toggle, bank mappings with human names, and computed bank IDs with copy', async () => {
    const putPayloads: unknown[] = []
    const execCommand = vi.fn(() => true)
    Object.assign(document, { execCommand })

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input)
        if (url.endsWith('/api/admin/memory-provider') && (!init?.method || init.method === 'GET')) {
          return new Response(
            JSON.stringify({
              providerKind: 'Hindsight',
              baseUrl: 'https://memory.example.com',
              bankPrefix: 'prod',
              apiKeySet: true,
              apiKeyLast4: '1234',
              mode: 'Augment',
              timeoutSeconds: 5,
              updatedAt: '2026-12-01T00:00:00Z',
              isolatePrivateByAgent: true,
              bankMappings: [
                {
                  id: 'm1',
                  targetKind: 'private',
                  targetId: 'p1',
                  agentId: 'jules',
                  bankId: 'legacy-alice-jules',
                  readOnly: true,
                },
              ],
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/admin/memory-provider') && init?.method === 'PUT') {
          putPayloads.push(JSON.parse(String(init.body)))
          return new Response(null, { status: 204 })
        }
        if (url.endsWith('/api/people')) {
          return new Response(
            JSON.stringify([{ id: 'p1', displayName: 'Alice', role: 'Admin', disabledAt: null }]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/admin/rooms')) {
          return new Response(
            JSON.stringify([{ id: 'r1', name: 'Engineering', kind: 'Shared' }]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/agents')) {
          return new Response(
            JSON.stringify([{ id: 'jules', displayName: 'Jules' }]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.endsWith('/api/admin/memory-provider/banks')) {
          return new Response(
            JSON.stringify({
              isolatePrivateByAgent: true,
              computedBanks: [
                {
                  targetKind: 'private',
                  targetId: 'p1',
                  targetName: 'Alice',
                  agentId: 'jules',
                  agentName: 'Jules',
                  bankId: 'prod:org:1111:private:p1:agent:jules',
                },
              ],
              mappings: [],
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        return new Response(JSON.stringify([]), { status: 200, headers: { 'content-type': 'application/json' } })
      }),
    )

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(ExternalMemoryCard, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
      },
    })
    await flushPromises()

    expect(wrapper.text()).toContain('Separate private memory banks per agent')
    expect(wrapper.text()).toContain('Alice')
    expect(wrapper.text()).toContain('Jules')
    expect(wrapper.text()).toContain('legacy-alice-jules')
    expect(wrapper.text()).toContain('Read-only')

    // Add a second mapping via inline builder
    const bankInput = wrapper.get('#ext-mapping-bank-id')
    await bankInput.setValue('legacy-alice-shared')
    const addBtn = wrapper.findAll('button').find((b) => b.text().includes('Add mapping'))
    expect(addBtn).toBeDefined()
    await addBtn!.trigger('click')
    expect(wrapper.text()).toContain('legacy-alice-shared')

    // Submit form
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(putPayloads.length).toBe(1)
    expect((putPayloads[0] as { isolatePrivateByAgent: boolean }).isolatePrivateByAgent).toBe(true)
    expect((putPayloads[0] as { bankMappings: { bankId: string }[] }).bankMappings.map((m) => m.bankId)).toEqual([
      'legacy-alice-jules',
      'legacy-alice-shared',
    ])

    // Expand Computed bank IDs and copy
    const toggleBtn = wrapper.findAll('button').find((b) => b.text().includes('Computed bank IDs'))
    expect(toggleBtn).toBeDefined()
    await toggleBtn!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('prod:org:1111:private:p1:agent:jules')

    const copyBtn = wrapper.findAll('button').find((b) => b.text().includes('Copy'))
    expect(copyBtn).toBeDefined()
    await copyBtn!.trigger('click')
    await flushPromises()
    expect(execCommand).toHaveBeenCalledWith('copy')
    expect(copyBtn!.text()).toContain('Copied')

    // Unchecking read-only reveals the exclude private chat writes option
    expect(wrapper.find('#ext-mapping-exclude-private').exists()).toBe(false)
    await wrapper.get('#ext-mapping-readonly').trigger('click')
    await flushPromises()
    expect(wrapper.find('#ext-mapping-exclude-private').exists()).toBe(true)
    expect(wrapper.text()).toContain('Exclude private chat writes')
  })
})
