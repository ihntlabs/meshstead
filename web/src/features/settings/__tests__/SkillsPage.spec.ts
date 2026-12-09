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
    reach: 'library',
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
    const libraryRow = makeRow({ id: 'sk-lib', reach: 'library', version: 2, sharedAgents: ['jules'] })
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
    const assignedLibRow = makeRow({
      id: 'sk-lib-2',
      name: 'web-research',
      description: 'Search and summarize docs.',
      reach: 'library',
      allAgents: true,
      sharedAgents: [],
      sharingRevision: 1,
    })

    const details: Record<string, SkillDetail> = {
      'sk-lib': { row: libraryRow, body: 'Library body', files: [], history: [] },
      'sk-room-priv': { row: privateRoomRow, body: 'Library body', files: [], history: [] },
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
          skills: [privateRoomRow, groupRoomRow, libraryRow, assignedLibRow],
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

    // Grouped into 2 cards: delegated-artifact-qa (primary = library) and web-research (library)
    const cards = wrapper.findAll('[data-skill]')
    expect(cards).toHaveLength(2)
    expect(cards[0]!.text()).toContain('delegated-artifact-qa')
    expect(cards[0]!.find('[data-shared-badge]').text()).toBe('Shared · Jules')
    expect(cards[0]!.find('[data-extra-copies]').text()).toContain('+ 2 thread copies')
    expect(cards[1]!.text()).toContain('web-research')
    expect(cards[1]!.find('[data-shared-badge]').text()).toBe('Shared · All agents')

    // Open delegated-artifact-qa -> opens library copy with scope switcher
    await cards[0]!.find('button').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-scope-switcher]').exists()).toBe(true)
    expect(wrapper.findAll('[data-scope-switch]')).toHaveLength(3)

    // Switch to group room copy (matchesWiderCopy: false)
    await wrapper.find('[data-scope-switch="sk-room-grp"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-wider-notice]').text()).toContain('Removing this thread copy will fall back to the shared library.')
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

  it('supports Shared library scope, 1-step room->library publish with expectedTargetVersion, and Manage agents with sharingRevision', async () => {
    const roomSkill = makeRow({
      id: 'sk-room-1',
      name: 'weather-svg',
      reach: 'room',
      roomId: 'r1',
      private: true,
      version: 4,
      canShare: true,
    })
    const existingLibSkill = makeRow({
      id: 'sk-lib-existing',
      name: 'weather-svg',
      reach: 'library',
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
        return jsonResponse({ skills: [roomSkill], hiddenCount: 0, bundled: [] })
      }
      if (url === '/api/skills/shared') {
        return jsonResponse({ skills: [existingLibSkill], hiddenCount: 0, bundled: [] })
      }
      if (url.startsWith('/api/agents/jules/skills/changes')) {
        return jsonResponse({ changes: [], ready: [], unread: 0, newest: null })
      }
      if (url === '/api/skills/sk-room-1') {
        return jsonResponse({ row: roomSkill, body: 'SVG weather steps', files: [], history: [] })
      }
      if (url === '/api/skills/sk-room-1/versions/4') {
        return jsonResponse({ number: 4, name: 'weather-svg', description: roomSkill.description, body: 'SVG weather steps', files: [] })
      }
      if (url === '/api/skills/sk-lib-existing') {
        return jsonResponse({ row: existingLibSkill, body: 'Library weather steps', files: [], history: [] })
      }
      if (url === '/api/skills/sk-room-1/share' && method === 'POST') {
        return jsonResponse({ skillId: 'sk-lib-existing' })
      }
      if (url === '/api/skills/sk-lib-existing/sharing' && method === 'PUT') {
        return jsonResponse({ skillId: 'sk-lib-existing', sharingRevision: 4, allAgents: true, sharedAgents: [] })
      }
      return jsonResponse({})
    })
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mountPage('Admin')
    await flushPromises()

    // Verify __shared__ is the first option in the scope selector
    const options = wrapper.findAll('[data-agent] option')
    expect(options[0]!.attributes('value')).toBe('__shared__')
    expect(options[0]!.text()).toBe('Shared library')

    // Open room skill -> Share to library in 1 step
    await wrapper.find('[data-skill] button').trigger('click')
    await flushPromises()
    await wrapper.find('[data-share]').trigger('click')
    await flushPromises()

    const preview = wrapper.find('[data-share-preview]').text()
    expect(preview).toContain('Replaces existing shared skill (v7).')
    expect(preview).toContain('Visible to admins and members with access to: Atlas, Jules.')

    await wrapper.find('[data-share-confirm]').trigger('click')
    await flushPromises()

    const shareCall = fetchMock.mock.calls.find(([u, i]) => u === '/api/skills/sk-room-1/share' && i?.method === 'POST')
    expect(shareCall).toBeTruthy()
    expect(JSON.parse(String(shareCall![1]!.body))).toEqual({
      version: 4,
      expectedTargetVersion: 7,
      allAgents: false,
      sharedAgents: ['atlas', 'jules'],
    })

    // Switch scope to Shared library (__shared__)
    await wrapper.find('[data-agent]').setValue('__shared__')
    await flushPromises()

    const sharedCard = wrapper.find('[data-skill]')
    expect(sharedCard.find('[data-shared-badge]').text()).toBe('Shared · Atlas')

    // Open library skill and Manage agents
    await sharedCard.find('button').trigger('click')
    await flushPromises()
    await wrapper.find('[data-manage-sharing]').trigger('click')
    await flushPromises()

    await wrapper.find('[data-manage-all-agents]').setValue(true)
    await wrapper.find('[data-manage-save]').trigger('click')
    await flushPromises()

    const manageCall = fetchMock.mock.calls.find(([u, i]) => u === '/api/skills/sk-lib-existing/sharing' && i?.method === 'PUT')
    expect(manageCall).toBeTruthy()
    expect(JSON.parse(String(manageCall![1]!.body))).toEqual({
      sharingRevision: 3,
      allAgents: true,
      sharedAgents: [],
    })
  })

  it('imports directly into Shared library and blocks non-admins from library import', async () => {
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
        return jsonResponse({ skillId: 'sk-new-lib', name: 'my-skill', version: 1, dropped: [] })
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

    // Admin can import directly into library scope
    const adminWrapper = mountPage('Admin')
    await flushPromises()
    await adminWrapper.find('[data-agent]').setValue('__shared__')
    await flushPromises()
    expect(adminWrapper.find('[data-import-open]').attributes('disabled')).toBeUndefined()

    await adminWrapper.find('[data-import-open]').trigger('click')
    await flushPromises()

    expect((adminWrapper.find('[data-import-scope]').element as HTMLSelectElement).value).toBe('library')
    expect(adminWrapper.find('[data-import-library-agents]').exists()).toBe(true)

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
