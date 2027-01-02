import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AuditLogTab from '@/features/admin/components/AuditLogTab.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const samplePeople = [
  { id: 'p-admin', displayName: 'Jeff', role: 'Admin' },
  { id: 'p-member', displayName: 'Amanda', role: 'Member' },
]

const sampleAuditRows = [
  {
    id: 'a1',
    category: 'org',
    kind: 'CostGovernanceUpdated',
    actor: 'p-admin',
    subject: null,
    roomId: null,
    jobId: null,
    agentId: null,
    host: null,
    port: null,
    at: '2026-12-10T15:30:00Z',
  },
  {
    id: 'a2',
    category: 'network',
    kind: 'Allowed',
    actor: 'p-admin',
    subject: null,
    roomId: null,
    jobId: null,
    agentId: null,
    host: 'git.internal',
    port: 443,
    at: '2026-12-10T14:00:00Z',
  },
  {
    id: 'a3',
    category: 'room',
    kind: 'OwnerChanged',
    actor: 'p-admin',
    subject: 'p-member',
    roomId: '11111111-1111-1111-1111-111111111111',
    jobId: null,
    agentId: null,
    host: null,
    port: null,
    at: '2026-12-10T13:00:00Z',
  },
  {
    id: 'a4',
    category: 'room',
    kind: 'RetentionChanged',
    actor: 'p-admin',
    subject: null,
    roomId: '11111111-1111-1111-1111-111111111111',
    jobId: null,
    agentId: null,
    host: null,
    port: null,
    at: '2026-12-10T12:30:00Z',
  },
]

describe('AuditLogTab', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('renders unified audit rows with resolved member names and switches category filter', async () => {
    const stub = stubApi({
      'GET /api/people': { status: 200, body: samplePeople },
      'GET /api/admin/audit-log': { status: 200, body: sampleAuditRows },
    } satisfies Record<string, Route>)

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(AuditLogTab, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
    })
    for (let i = 0; i < 4; i++) await flush()

    const rows = wrapper.findAll('tr[data-audit-row]')
    expect(rows).toHaveLength(4)
    expect(rows[0]!.text()).toContain('Updated cost governance')
    expect(rows[0]!.text()).toContain('Jeff')
    expect(rows[1]!.text()).toContain('git.internal:443')
    expect(rows[2]!.text()).toContain('Member: Amanda')
    expect(rows[3]!.text()).toContain('Updated chat retention')

    await wrapper.get('[data-audit-category="network"]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const requestedUrls = stub.fetchMock.mock.calls.map(([url]) => String(url))
    expect(requestedUrls.some((u) => u.includes('/api/admin/audit-log?category=network'))).toBe(true)
  })

  it('shows empty state when no audit rows exist and retry on error', async () => {
    stubApi({
      'GET /api/people': { status: 200, body: [] },
      'GET /api/admin/audit-log': { status: 200, body: [] },
    } satisfies Record<string, Route>)

    const pinia = createPinia()
    setActivePinia(pinia)
    const emptyWrapper = mount(AuditLogTab, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
    })
    for (let i = 0; i < 4; i++) await flush()

    expect(emptyWrapper.find('[data-audit-empty]').exists()).toBe(true)
    expect(emptyWrapper.text()).toContain('No audit events yet')

    stubApi({
      'GET /api/people': { status: 200, body: [] },
      'GET /api/admin/audit-log': { status: 500, body: { title: 'Audit store offline' } },
    } satisfies Record<string, Route>)

    const errorWrapper = mount(AuditLogTab, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
    })
    for (let i = 0; i < 4; i++) await flush()

    expect(errorWrapper.get('[data-audit-error]').text()).toContain('Audit store offline')
  })

  it('renders readable labels for Ollama model audit events', async () => {
    const ollamaAuditRows = [
      {
        id: 'o1',
        category: 'org',
        kind: 'OllamaModelPullStarted',
        actor: 'p-admin',
        subject: null,
        roomId: null,
        jobId: null,
        agentId: null,
        host: null,
        port: null,
        at: '2026-12-10T16:00:00Z',
      },
      {
        id: 'o2',
        category: 'org',
        kind: 'OllamaModelPullCancelled',
        actor: 'p-admin',
        subject: null,
        roomId: null,
        jobId: null,
        agentId: null,
        host: null,
        port: null,
        at: '2026-12-10T16:01:00Z',
      },
      {
        id: 'o3',
        category: 'org',
        kind: 'OllamaModelRemoved',
        actor: 'p-admin',
        subject: null,
        roomId: null,
        jobId: null,
        agentId: null,
        host: null,
        port: null,
        at: '2026-12-10T16:02:00Z',
      },
    ]

    stubApi({
      'GET /api/people': { status: 200, body: samplePeople },
      'GET /api/admin/audit-log': { status: 200, body: ollamaAuditRows },
    } satisfies Record<string, Route>)

    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(AuditLogTab, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
    })
    for (let i = 0; i < 4; i++) await flush()

    const rows = wrapper.findAll('tr[data-audit-row]')
    expect(rows).toHaveLength(3)
    expect(rows[0]!.text()).toContain('Started Ollama model pull')
    expect(rows[1]!.text()).toContain('Cancelled Ollama model pull')
    expect(rows[2]!.text()).toContain('Removed Ollama model')
  })
})
