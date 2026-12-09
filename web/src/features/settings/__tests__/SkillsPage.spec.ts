import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'
import SkillsPage from '../pages/SkillsPage.vue'
import type { SkillDetail, SkillRow } from '../skillsApi'

vi.mock('vue-sonner', () => ({
  toast: {
    info: vi.fn(),
    success: vi.fn(),
    error: vi.fn(),
  },
}))

function makeRow(overrides: Partial<SkillRow> = {}): SkillRow {
  return {
    id: 'skill-1',
    name: 'delegated-artifact-qa',
    description: 'Verify delegated artifacts before handoff.',
    reach: 'agent',
    roomId: null,
    roomName: null,
    private: false,
    imported: false,
    version: 2,
    lastChangeAt: '2026-12-08T12:00:00Z',
    canShare: false,
    canDelete: true,
    canEdit: true,
    sharedVersion: null,
    allAgents: false,
    sharedAgents: [],
    sharingRevision: 0,
    matchesWiderCopy: false,
    canShareOrg: false,
    canManageSharing: false,
    ...overrides,
  }
}

function jsonResponse(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'content-type': 'application/json' },
  })
}

const dialogStubs = {
  AdminPage: { template: '<div><slot /></div>' },
  Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
  DialogContent: { template: '<div><slot /></div>' },
  DialogHeader: { template: '<div><slot /></div>' },
  DialogTitle: { template: '<h2><slot /></h2>' },
  DialogDescription: { template: '<p><slot /></p>' },
  DialogFooter: { template: '<div><slot /></div>' },
}

describe('SkillsPage', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  function mountPage(role: 'Admin' | 'Member' = 'Admin') {
    const session = useSession()
    session.me = {
      personId: 'p1',
      orgId: 'o1',
      orgName: 'Test Org',
      displayName: 'Test User',
      role,
      timeZone: 'America/New_York',
      hasPasskey: false,
      hasPassword: true,
      signInName: 'test',
    } as typeof session.me

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    return mount(SkillsPage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
        stubs: dialogStubs,
      },
    })
  }

  it('groups duplicate skill names into a single card, switches scopes, and retires matching thread copy', async () => {
    const agentRow = makeRow({ id: 'sk-agent', reach: 'agent', version: 2, canShareOrg: true })
    const privateRoomRow = makeRow({
      id: 'sk-room-priv',
      reach: 'room',
      roomId: 'r1',
      private: true,
      version: 1,
      matchesWiderCopy: true,
      canDelete: true,
    })
    const groupRoomRow = makeRow({
      id: 'sk-room-grp',
      reach: 'room',
      roomId: 'r2',
      roomName: 'Team Chat',
      private: false,
      version: 3,
      matchesWiderCopy: false,
      canDelete: true,
    })
    const assignedOrgRow = makeRow({
      id: 'sk-org-1',
      name: 'web-research',
      description: 'Search and summarize docs.',
      reach: 'org',
      allAgents: true,
      sharedAgents: [],
      sharingRevision: 1,
    })

    const details: Record<string, SkillDetail> = {
      'sk-agent': { row: agentRow, body: 'Agent body', files: [], history: [] },
      'sk-room-priv': { row: privateRoomRow, body: 'Agent body', files: [], history: [] },
      'sk-room-grp': { row: groupRoomRow, body: 'Custom group body', files: [], history: [] },
    }

    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input)
      const method = init?.method ?? 'GET'
      if (url === '/api/agents') {
        return jsonResponse([
          { id: 'jules', displayName: 'Jules' },
          { id: 'atlas', displayName: 'Atlas' },
        ])
      }
      if (url === '/api/agents/jules/skills') {
        return jsonResponse({
          skills: [privateRoomRow, groupRoomRow, agentRow, assignedOrgRow],
          hiddenCount: 0,
          bundled: [],
        })
      }
      if (url.startsWith('/api/agents/jules/skills/changes')) {
        return jsonResponse({ changes: [], ready: [], unread: 0, newest: null })
      }
      if (url.startsWith('/api/skills/') && method === 'GET') {
        const id = url.split('/api/skills/')[1]!
        return jsonResponse(details[id])
      }
      if (url === '/api/skills/sk-room-priv' && method === 'DELETE') {
        return jsonResponse({})
      }
      return jsonResponse({})
    })
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mountPage('Admin')
    await flushPromises()

    // Grouped into 2 cards: delegated-artifact-qa (primary = agent) and web-research (org)
    const cards = wrapper.findAll('[data-skill]')
    expect(cards).toHaveLength(2)
    expect(cards[0]!.text()).toContain('delegated-artifact-qa')
    expect(cards[0]!.find('[data-extra-copies]').text()).toContain('+ 2 thread copies')
    expect(cards[1]!.text()).toContain('web-research')
    expect(cards[1]!.find('[data-shared-badge]').text()).toBe('Shared · All agents')

    // Open delegated-artifact-qa -> opens agent copy with scope switcher
    await cards[0]!.find('button').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-scope-switcher]').exists()).toBe(true)
    expect(wrapper.findAll('[data-scope-switch]')).toHaveLength(3)

    // Switch to group room copy (matchesWiderCopy: false)
    await wrapper.find('[data-scope-switch="sk-room-grp"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-wider-notice]').text()).toContain('Removing this thread copy will fall back to all Jules threads.')
    expect(wrapper.find('[data-matches-wider]').exists()).toBe(false)

    // Switch to private room copy (matchesWiderCopy: true)
    await wrapper.find('[data-scope-switch="sk-room-priv"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-matches-wider]').text()).toContain('Identical to wider copy')
    expect(wrapper.find('[data-remove-thread-copy]').exists()).toBe(true)

    // Retire the private thread copy
    await wrapper.find('[data-remove-thread-copy]').trigger('click')
    await flushPromises()
    await wrapper.find('[data-delete-confirm]').trigger('click')
    await flushPromises()

    expect(fetchMock).toHaveBeenCalledWith('/api/skills/sk-room-priv', expect.objectContaining({ method: 'DELETE' }))
  })

  it('supports Shared across agents scope, agent->org publish with expectedTargetVersion, and Manage agents with sharingRevision', async () => {
    const agentSkill = makeRow({
      id: 'sk-agent-1',
      name: 'weather-svg',
      reach: 'agent',
      version: 4,
      canShareOrg: true,
    })
    const existingOrgSkill = makeRow({
      id: 'sk-org-existing',
      name: 'weather-svg',
      reach: 'org',
      version: 7,
      allAgents: false,
      sharedAgents: ['atlas'],
      sharingRevision: 3,
      canManageSharing: true,
    })

    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input)
      const method = init?.method ?? 'GET'
      if (url === '/api/agents') {
        return jsonResponse([
          { id: 'jules', displayName: 'Jules' },
          { id: 'atlas', displayName: 'Atlas' },
        ])
      }
      if (url === '/api/agents/jules/skills') {
        return jsonResponse({ skills: [agentSkill], hiddenCount: 0, bundled: [] })
      }
      if (url === '/api/skills/shared') {
        return jsonResponse({ skills: [existingOrgSkill], hiddenCount: 0, bundled: [] })
      }
      if (url.startsWith('/api/agents/jules/skills/changes')) {
        return jsonResponse({ changes: [], ready: [], unread: 0, newest: null })
      }
      if (url === '/api/skills/sk-agent-1') {
        return jsonResponse({ row: agentSkill, body: 'SVG weather steps', files: [], history: [] })
      }
      if (url === '/api/skills/sk-agent-1/versions/4') {
        return jsonResponse({ number: 4, name: 'weather-svg', description: agentSkill.description, body: 'SVG weather steps', files: [] })
      }
      if (url === '/api/skills/sk-org-existing') {
        return jsonResponse({ row: existingOrgSkill, body: 'Org weather steps', files: [], history: [] })
      }
      if (url === '/api/skills/sk-agent-1/share' && method === 'POST') {
        return jsonResponse({ skillId: 'sk-org-existing' })
      }
      if (url === '/api/skills/sk-org-existing/sharing' && method === 'PUT') {
        return jsonResponse({ skillId: 'sk-org-existing', sharingRevision: 4, allAgents: true, sharedAgents: [] })
      }
      return jsonResponse({})
    })
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mountPage('Admin')
    await flushPromises()

    // Verify __shared__ is the first option in the scope selector
    const options = wrapper.findAll('[data-agent] option')
    expect(options[0]!.attributes('value')).toBe('__shared__')
    expect(options[0]!.text()).toBe('Shared across agents')

    // Open agent skill -> Share across agents
    await wrapper.find('[data-skill] button').trigger('click')
    await flushPromises()
    await wrapper.find('[data-share-org]').trigger('click')
    await flushPromises()

    const preview = wrapper.find('[data-share-org-preview]').text()
    expect(preview).toContain('Replaces existing shared skill (v7).')
    expect(preview).toContain('Visible to admins and members with access to: Atlas.')

    await wrapper.find('[data-share-org-confirm]').trigger('click')
    await flushPromises()

    const shareCall = fetchMock.mock.calls.find(([u, i]) => u === '/api/skills/sk-agent-1/share' && i?.method === 'POST')
    expect(shareCall).toBeTruthy()
    expect(JSON.parse(String(shareCall![1]!.body))).toEqual({
      version: 4,
      target: 'org',
      expectedTargetVersion: 7,
      allAgents: false,
      sharedAgents: ['atlas'],
    })

    // Switch scope to Shared across agents (__shared__)
    await wrapper.find('[data-agent]').setValue('__shared__')
    await flushPromises()

    const sharedCard = wrapper.find('[data-skill]')
    expect(sharedCard.find('[data-shared-badge]').text()).toBe('Shared · 1 agent')

    // Open org skill and Manage agents
    await sharedCard.find('button').trigger('click')
    await flushPromises()
    await wrapper.find('[data-manage-sharing]').trigger('click')
    await flushPromises()

    await wrapper.find('[data-manage-all-agents]').setValue(true)
    await wrapper.find('[data-manage-save]').trigger('click')
    await flushPromises()

    const manageCall = fetchMock.mock.calls.find(([u, i]) => u === '/api/skills/sk-org-existing/sharing' && i?.method === 'PUT')
    expect(manageCall).toBeTruthy()
    expect(JSON.parse(String(manageCall![1]!.body))).toEqual({
      sharingRevision: 3,
      allAgents: true,
      sharedAgents: [],
    })
  })

  it('imports directly into Shared across agents (org) and blocks non-admins from org import', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL, _init?: RequestInit) => {
      const url = String(input)
      if (url === '/api/agents') {
        return jsonResponse([{ id: 'jules', displayName: 'Jules' }])
      }
      if (url === '/api/agents/jules/skills') {
        return jsonResponse({ skills: [], hiddenCount: 0, bundled: [] })
      }
      if (url === '/api/skills/shared') {
        return jsonResponse({ skills: [], hiddenCount: 0, bundled: [] })
      }
      if (url.startsWith('/api/agents/jules/skills/changes')) {
        return jsonResponse({ changes: [], ready: [], unread: 0, newest: null })
      }
      if (url === '/api/skills/shared/import') {
        return jsonResponse({ skillId: 'sk-new-org', name: 'my-skill', version: 1, dropped: [] })
      }
      return jsonResponse({})
    })
    vi.stubGlobal('fetch', fetchMock)

    // Non-admin cannot import when __shared__ is selected
    const memberWrapper = mountPage('Member')
    await flushPromises()
    await memberWrapper.find('[data-agent]').setValue('__shared__')
    await flushPromises()
    expect(memberWrapper.find('[data-import-open]').attributes('disabled')).toBeDefined()

    // Admin can import directly into org scope
    const adminWrapper = mountPage('Admin')
    await flushPromises()
    await adminWrapper.find('[data-agent]').setValue('__shared__')
    await flushPromises()
    expect(adminWrapper.find('[data-import-open]').attributes('disabled')).toBeUndefined()

    await adminWrapper.find('[data-import-open]').trigger('click')
    await flushPromises()

    expect((adminWrapper.find('[data-import-scope]').element as HTMLSelectElement).value).toBe('org')
    expect(adminWrapper.find('[data-import-org-agents]').exists()).toBe(true)

    const file = new File(['---\nname: my-skill\ndescription: A shared skill\n---\nDo things'], 'SKILL.md', { type: 'text/markdown' })
    Object.defineProperty(file, 'text', { value: async () => '---\nname: my-skill\ndescription: A shared skill\n---\nDo things' })
    const fileInput = adminWrapper.find('[data-import-file]').element as HTMLInputElement
    Object.defineProperty(fileInput, 'files', { value: [file], configurable: true })
    await adminWrapper.find('[data-import-file]').trigger('change')
    await flushPromises()

    await adminWrapper.find('form').trigger('submit.prevent')
    await flushPromises()

    const importCall = fetchMock.mock.calls.find(([u]) => u === '/api/skills/shared/import')
    expect(importCall).toBeTruthy()
    const form = importCall![1]!.body as FormData
    expect(form.get('allAgents')).toBe('true')
  })
})
