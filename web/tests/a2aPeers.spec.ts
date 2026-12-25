import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import AgentsPage from '@/features/admin/pages/AgentsPage.vue'
import type { AgentSummary } from '@/features/chat/types'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

function makeRouter() {
  return createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
}

const dialogStubs = {
  Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
  DialogContent: { template: '<div><slot /></div>' },
  DialogHeader: { template: '<div><slot /></div>' },
  DialogTitle: { template: '<h3><slot /></h3>' },
  DialogDescription: { template: '<p><slot /></p>' },
  DialogFooter: { template: '<div><slot /></div>' },
}

const a2aAgent: AgentSummary = {
  id: 'research-peer',
  displayName: 'Research Peer',
  role: 'External literature search agent',
  runtime: 'ExternalA2a',
  groupIds: [],
  a2a: {
    baseUrl: 'https://peer.example.com',
    rpcEndpointUrl: 'https://peer.example.com/rpc',
    agentCardUrl: 'https://peer.example.com/.well-known/agent-card.json',
    allowInternalNetwork: false,
    allowSelfHost: false,
    authScheme: 'Bearer',
    authHeaderName: null,
    hasAuthToken: true,
    streamingSupported: true,
    skills: [
      { id: 'search', name: 'Web Search', description: 'Search external docs' },
      { id: 'summarize', name: 'Summarize', description: null },
    ],
    lastDiscoveredAt: '2026-12-19T12:00:00Z',
  },
}

let mounted: VueWrapper | null = null

describe('A2A peer agents in AgentsPage', () => {
  afterEach(() => {
    mounted?.unmount()
    mounted = null
    vi.unstubAllGlobals()
  })

  it('discovers Agent Card, creates an A2A peer, renders badge, disables native controls, and supports Edit/Rediscover', async () => {
    const { fetchMock, calls } = stubApi({
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
      'GET /api/skills/unread': { status: 200, body: { byAgent: {}, total: 0 } },
      'GET /api/agents': { status: 200, body: [a2aAgent] },
      'GET /api/admin/providers': { status: 200, body: ['openai'] },
      'GET /api/admin/tools': { status: 200, body: [] },
      'GET /api/admin/sandbox': {
        status: 200,
        body: { configured: true, reachable: true, imagePresent: true, warnings: [], problem: null, network: { on: true, since: null, byName: null }, machine: null, isolation: null, isolationReason: null, machines: null },
      },
      'GET /api/admin/soul-templates': { status: 200, body: [] },
      'GET /api/groups': { status: 200, body: [] },
      'GET /api/knowledge/collections': { status: 200, body: [] },
      'GET /api/agents/research-peer/platform-prompt': {
        status: 200,
        body: { nameLine: 'Research Peer', blocks: [], tailExample: '', listeningExample: '' },
      },
      'POST /api/admin/a2a-agents/discover': {
        status: 200,
        body: {
          baseUrl: 'https://ops-peer.example.com',
          rpcEndpointUrl: 'https://ops-peer.example.com/a2a',
          agentCardUrl: 'https://ops-peer.example.com/.well-known/agent-card.json',
          name: 'Ops Peer',
          description: 'Handles incident runbooks',
          protocolVersion: '1.0',
          streamingSupported: true,
          isInternalHost: false,
          resolvedAddresses: ['203.0.113.10'],
          skills: [{ id: 'runbook', name: 'Runbook Lookup', description: 'Reads runbooks' }],
        },
      },
      'POST /api/admin/a2a-agents': { status: 201, body: { id: 'ops-peer' } },
      'PUT /api/admin/a2a-agents/research-peer': { status: 204 },
    })

    const wrapper = mount(AgentsPage, {
      global: {
        plugins: [createPinia(), makeRouter(), queryPlugin(testQueryClient())],
        stubs: dialogStubs,
      },
    })
    mounted = wrapper
    for (let i = 0; i < 6; i++) await flush()

    // Shows A2A Peer badge in list
    expect(wrapper.get('[data-a2a-peer-badge]').text()).toBe('A2A Peer')

    // Click existing A2A peer inside main page (not sidebar) -> native controls disabled, Edit/Rediscover visible, Archive enabled
    const peerBtn = wrapper.get('main').findAll('button').find((b) => b.text().includes('Research Peer'))
    expect(peerBtn).toBeDefined()
    await peerBtn!.trigger('click')
    await flush()

    expect(wrapper.get('[data-external-a2a-notice]').text()).toContain('https://peer.example.com')
    expect(wrapper.get('[data-external-a2a-notice]').text()).toContain('Web Search')
    expect(wrapper.get('#agent-provider').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-archive-agent]').attributes('disabled')).toBeUndefined()

    // Open Add agent chooser -> Remote A2A peer -> Discover -> Preview skills -> Save
    await wrapper.get('[data-open-add-agent]').trigger('click')
    await flush()
    await wrapper.get('[data-choose-agent-a2a]').trigger('click')
    await flush()

    await wrapper.get('[data-a2a-url]').setValue('https://ops-peer.example.com')
    await wrapper.get('[data-a2a-discover-btn]').trigger('click')
    await flush()
    await flush()

    expect(wrapper.get('[data-a2a-card-preview]').text()).toContain('Ops Peer')
    expect(wrapper.get('[data-a2a-skill="runbook"]').text()).toBe('Runbook Lookup')
    expect((wrapper.get('[data-a2a-id]').element as HTMLInputElement).value).toBe('ops-peer')

    await wrapper.get('[data-a2a-save-btn]').trigger('submit')
    await flush()
    await flush()

    const createCall = fetchMock.mock.calls.find(
      ([url, init]) => String(url).endsWith('/api/admin/a2a-agents') && init?.method === 'POST',
    )
    expect(createCall).toBeDefined()
    expect(JSON.parse(String(createCall![1]!.body))).toMatchObject({
      id: 'ops-peer',
      displayName: 'Ops Peer',
      url: 'https://ops-peer.example.com',
      authScheme: 'None',
    })

    // Open Edit / Rediscover for existing agent
    await wrapper.get('[data-edit-a2a-peer]').trigger('click')
    await flush()
    expect((wrapper.get('[data-a2a-url]').element as HTMLInputElement).value).toBe('https://peer.example.com')
    await wrapper.get('[data-a2a-save-btn]').trigger('submit')
    await flush()
    await flush()
    expect(calls).toContain('PUT /api/admin/a2a-agents/research-peer')
  })

  it('Add agent chooser supports Bridged CLI presets and Native agent selection', async () => {
    stubApi({
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/jobs/inbox/unread': { status: 200, body: { count: 0 } },
      'GET /api/skills/unread': { status: 200, body: { byAgent: {}, total: 0 } },
      'GET /api/agents': { status: 200, body: [] },
      'GET /api/admin/providers': { status: 200, body: ['openai'] },
      'GET /api/admin/tools': { status: 200, body: [] },
      'GET /api/admin/sandbox': {
        status: 200,
        body: { configured: true, reachable: true, imagePresent: true, warnings: [], problem: null, network: { on: true, since: null, byName: null }, machine: null, isolation: null, isolationReason: null, machines: null },
      },
      'GET /api/admin/soul-templates': { status: 200, body: [] },
      'GET /api/groups': { status: 200, body: [] },
      'GET /api/knowledge/collections': { status: 200, body: [] },
    })

    const wrapper = mount(AgentsPage, {
      global: {
        plugins: [createPinia(), makeRouter(), queryPlugin(testQueryClient())],
        stubs: {
          ...dialogStubs,
          RouterLink: { props: ['to'], template: '<a :href="String(to)"><slot /></a>' },
        },
      },
    })
    mounted = wrapper
    for (let i = 0; i < 6; i++) await flush()

    await wrapper.get('[data-open-add-agent]').trigger('click')
    await flush()
    await wrapper.get('[data-choose-agent-bridged]').trigger('click')
    await flush()

    expect(wrapper.get('[data-bridged-cli-command]').text()).toBe('meshstead-node agent add claude-code')
    await wrapper.get('[data-cli-preset="hermes"]').trigger('click')
    expect(wrapper.get('[data-bridged-cli-command]').text()).toBe('meshstead-node agent add hermes')
    expect(wrapper.get('[data-bridged-link-devices]').attributes('href')).toBe('/settings/devices')
    expect(wrapper.get('[data-bridged-link-hosts]').attributes('href')).toBe('/admin/infrastructure?tab=hosts')
  })
})
