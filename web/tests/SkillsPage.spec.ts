import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import SkillsPage from '@/features/settings/pages/SkillsPage.vue'
import type { SkillDetail, SkillRow } from '@/features/settings/skillsApi'
import { Select } from '@/shared/ui/select'
import { flush, queryPlugin, type Route, stubApi, stubApiDeferred, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []
const row: SkillRow = {
  id: 's1', name: 'deploy-notes', description: 'How to write them', reach: 'room', roomName: null, private: true,
  version: 3, lastChangeAt: '2026-11-25T12:00:00Z', canShare: true, canDelete: true, canEdit: true, sharedVersion: null,
}
const detail = (over: Partial<SkillRow> = {}) => ({
  row: { ...row, ...over }, body: 'Use <script>alert(1)</script> never', files: [{ path: 'run.sh', bytes: 9 }],
  history: [{ changeId: 'c3', kind: 'Patched', by: 'Agent', personName: null, at: row.lastChangeAt, number: 3, undone: false, canUndo: false }],
})

async function mountPage(extra: Record<string, Route> = {}, deferred?: string) {
  const routes: Record<string, Route> = {
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
    'GET /api/skills/shared': { status: 200, body: { skills: [], hiddenCount: 0, bundled: [] } },
    'GET /api/agents/jules/skills': { status: 200, body: { skills: [row], hiddenCount: 2, bundled: [] } },
    'GET /api/agents/jules/skills/changes': { status: 200, body: { changes: [], ready: [], unread: 0, newest: null } },
    'GET /api/skills/s1': { status: 200, body: detail() },
    'GET /api/skills/s1/versions/3': { status: 200, body: { number: 3, name: 'deploy-notes', description: 'd', body: 'b', files: [{ path: 'run.sh', text: 'echo hello' }] } },
    ...extra,
  }
  const stub = deferred ? stubApiDeferred(routes, deferred) : { ...stubApi(routes), release: (_: Route) => {} }
  setActivePinia(createPinia())
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:all(.*)*', component: { template: '<div />' } }] })
  const wrapper = mount(SkillsPage, { global: { plugins: [router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  await flush()
  await flush()
  return { wrapper, stub }
}
const click = async (selector: string) => {
  document.querySelector<HTMLElement>(selector)!.click()
  await flush()
  await flush()
}

afterEach(() => mounted.splice(0).forEach((w) => w.unmount()))

describe('the skills page', () => {
  it("lists an agent's skills and says some are not shown", async () => {
    const { wrapper } = await mountPage()
    expect(wrapper.find('[data-skill]').text()).toContain('deploy-notes')
    expect(wrapper.find('[data-hidden]').text()).toContain('2 more')
  })

  it('shows what a review changed with undo on the newest change, and marks it seen', async () => {
    const change = { skillId: 's1', name: 'deploy-notes', kind: 'Patched', by: 'Reviewer', personName: null, at: '2026-11-25T12:00:00Z', undone: false, canUndo: true, evidence: 'PersonCorrection', citedLine: 'No: <b>test</b> first.', replacedCorrection: false }
    const { wrapper, stub } = await mountPage({
      'GET /api/agents/jules/skills/changes': { status: 200, body: {
        changes: [{ ...change, changeId: 'c3', number: 3 }, { ...change, changeId: 'c2', number: 2 }],
        ready: [{ skillId: 's1', name: 'deploy-notes', version: 3 }], unread: 2, newest: '2026-11-25T12:00:00Z' } },
      'POST /api/agents/jules/skills/seen': { status: 204 },
      'GET /api/skills/unread': { status: 200, body: [] },
      'POST /api/skill-changes/c3/undo': { status: 204 },
    })
    const rows = wrapper.findAll('[data-recent-change]')
    expect(rows[0]!.text()).toContain("deploy-notes: Updated by the reviewer, 11/25/2026, citing a person's message")
    expect(rows[0]!.text()).toContain('“No: <b>test</b> first.”')
    expect(rows[1]!.find('[data-recent-undo]').exists()).toBe(false)
    expect(wrapper.get('[data-ready]').text()).toContain('is ready to share across all Jules threads.')
    expect(stub.calls).toContain('POST /api/agents/jules/skills/seen')
    await rows[0]!.get('[data-recent-undo]').trigger('click')
    await flush()
    expect(stub.calls).toContain('POST /api/skill-changes/c3/undo')
    await wrapper.get('[data-ready] button').trigger('click')
    await flush()
    await flush()
    expect(document.querySelector('[data-share-file]')!.textContent).toContain('echo hello')
  })

  it('shows a body as text', async () => {
    await mountPage()
    await click('[data-skill] button')
    expect(document.querySelector('[data-body]')!.textContent).toContain('<script>')
    expect(document.querySelector('[data-body] script')).toBeNull()
  })

  it('offers no act the person may not do', async () => {
    await mountPage({ 'GET /api/skills/s1': { status: 200, body: detail({ canShare: false, canDelete: false, canEdit: false }) } })
    await click('[data-skill] button')
    expect(document.querySelector('[data-share], [data-delete], [data-undo], [data-edit]')).toBeNull()
  })

  it('shows the files before it shares', async () => {
    const { stub } = await mountPage({ 'POST /api/skills/s1/share': { status: 200, body: { skillId: 's2' } } })
    await click('[data-skill] button')
    await click('[data-share]')
    expect(document.querySelector('[data-share-file]')!.textContent).toContain('echo hello')
    expect(stub.calls).not.toContain('POST /api/skills/s1/share')
    await click('[data-share-confirm]')
    expect(stub.calls).toContain('POST /api/skills/s1/share')
  })

  it('asks before it deletes and shows a refusal', async () => {
    const { stub } = await mountPage({ 'DELETE /api/skills/s1': { status: 409, body: { title: 'It changed. Look again.' } } })
    await click('[data-skill] button')
    await click('[data-delete]')
    expect(stub.calls).not.toContain('DELETE /api/skills/s1')
    await click('[data-delete-confirm]')
    expect(document.querySelector('[data-act-error]')!.textContent).toContain('It changed. Look again.')
  })

  const type = async (selector: string, text: string) => {
    const el = document.querySelector<HTMLTextAreaElement>(selector)!
    el.value = text
    el.dispatchEvent(new Event('input'))
    await flush()
  }

  it('saves only what was changed, with the version that was opened', async () => {
    const { stub } = await mountPage({ 'PUT /api/skills/s1': { status: 204 } })
    await click('[data-skill] button')
    await click('[data-edit]')
    await type('[data-edit-body]', 'Better steps')
    await type('[data-edit-file="run.sh"]', 'echo bye')
    await click('[data-edit-save]')
    const put = stub.fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string)).toEqual({ version: 3, body: 'Better steps', files: [{ path: 'run.sh', text: 'echo bye' }] })
    expect(document.querySelector('[data-edit-body]')).toBeNull()
  })

  it('keeps what was typed through a refusal and a refetch', async () => {
    await mountPage({ 'PUT /api/skills/s1': { status: 409, body: { title: 'This skill changed since you opened it.' } } })
    await click('[data-skill] button')
    await click('[data-edit]')
    await type('[data-edit-body]', 'Better steps')
    // The refusal reads the skill again as well.
    await click('[data-edit-save]')
    expect(document.querySelector('[data-act-error]')!.textContent).toContain('This skill changed since you opened it.')
    expect(document.querySelector<HTMLTextAreaElement>('[data-edit-body]')!.value).toBe('Better steps')
  })

  it('keeps a newer draft when an earlier save answers late', async () => {
    const { stub } = await mountPage({}, 'PUT /api/skills/s1')
    await click('[data-skill] button')
    await click('[data-edit]')
    await type('[data-edit-body]', 'First')
    await click('[data-edit-save]')
    expect(document.querySelector<HTMLFieldSetElement>('[data-edit-fields]')!.disabled).toBe(true)
    await click('[data-edit-cancel]')
    await click('[data-edit]')
    await type('[data-edit-body]', 'Second')
    stub.release({ status: 204 })
    await flush()
    await flush()
    expect(document.querySelector<HTMLTextAreaElement>('[data-edit-body]')!.value).toBe('Second')
  })

  it('says who gets a skill before it is shared', async () => {
    await mountPage()
    await click('[data-skill] button')
    expect(document.querySelector('[data-share]')!.textContent).toContain('Use in all Jules threads')
    await click('[data-share]')
    const said = document.querySelector('[role="dialog"]')!.textContent!
    for (const words of ['Makes this skill available to everyone using Jules', 'private threads', 'other agents do not receive it']) expect(said).toContain(words)
  })

  it.each([
    [null, 'Private thread'],
    [3, 'Private thread · shared in library'],
    [2, 'Private thread · shared in library · updated since'],
  ])('says whether a copy is shared (%s)', async (sharedVersion, words) => {
    const { wrapper } = await mountPage({ 'GET /api/agents/jules/skills': { status: 200, body: { skills: [{ ...row, sharedVersion }], hiddenCount: 0, bundled: [] } } })
    expect(wrapper.get('[data-where]').text().split(' · changed 1')[0]).toBe(words)
  })

  it('opens the shared copy, which is deleted as a copy', async () => {
    const copy: SkillRow = { ...row, id: 's2', reach: 'library', private: false, sharedAgents: ['jules'] }
    await mountPage({
      'GET /api/agents/jules/skills': { status: 200, body: { skills: [{ ...row, sharedVersion: 3 }, copy], hiddenCount: 0, bundled: [] } },
      'GET /api/skills/s1': { status: 200, body: detail({ sharedVersion: 3 }) },
      'GET /api/skills/s2': { status: 200, body: detail({ id: 's2', reach: 'library', private: false, sharedAgents: ['jules'] }) },
    })
    expect(document.querySelectorAll('[data-where]')).toHaveLength(1)
    expect(document.querySelector('[data-where]')!.textContent).toContain('Shared · Jules')
    expect(document.querySelector('[data-extra-copies]')!.textContent).toContain('+ 1 thread copy')
    await click('[data-skill] button')
    expect(document.querySelector('[data-delete]')!.textContent).toContain('Delete shared skill')
    await click('[data-delete]')
    expect(document.querySelector('[role="dialog"]')!.textContent).toContain('Removes this shared skill and its history')
  })

  it('offers export .md and .zip links for an open skill', async () => {
    await mountPage()
    await click('[data-skill] button')
    expect(document.querySelector('[data-export-md]')!.getAttribute('href')).toBe('/api/skills/s1/export?format=md')
    expect(document.querySelector('[data-export-zip]')!.getAttribute('href')).toBe('/api/skills/s1/export?format=zip')
  })

  it('previews and imports a skill pack file', async () => {
    const { wrapper, stub } = await mountPage({
      'GET /api/rooms': { status: 200, body: [{ id: 'r1', name: 'General', agents: ['jules'], archivedAt: null }] },
      'POST /api/agents/jules/skills/import': { status: 200, body: { skillId: 's9', name: 'packed-skill', version: 1, dropped: [] } },
    })
    await wrapper.get('[data-import-open]').trigger('click')
    await flush()

    const roomSelect = wrapper.findAllComponents(Select).find((s) => s.find('[data-import-room]').exists())
    expect(roomSelect).toBeDefined()
    roomSelect!.vm.$emit('update:modelValue', 'r1')
    await flush()

    const file = new File(['---\nname: packed-skill\ndescription: Imported from pack\n---\n\nDo the thing.\n'], 'SKILL.md', { type: 'text/markdown' })
    Object.defineProperty(file, 'text', { value: () => Promise.resolve('---\nname: packed-skill\ndescription: Imported from pack\n---\n\nDo the thing.\n') })
    const input = document.querySelector<HTMLInputElement>('[data-import-file]')!
    Object.defineProperty(input, 'files', { value: [file], configurable: true })
    input.dispatchEvent(new Event('change'))
    await flush()
    await flush()

    const preview = document.querySelector('[data-import-preview]')!
    expect(preview.textContent).toContain('packed-skill')
    expect(preview.textContent).toContain('Imported from pack')
    expect(preview.textContent).toContain('Do the thing.')

    document.querySelector<HTMLButtonElement>('[data-import-submit]')!.click()
    await flush()
    await flush()
    expect(stub.calls).toContain('POST /api/agents/jules/skills/import')
  })
})

describe('SkillsPage grouping, sharing & library import', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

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

  function mountSkills(role: 'Admin' | 'Member' = 'Admin') {
    setActivePinia(createPinia())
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

    const wrapper = mount(SkillsPage, {
      global: {
        plugins: [queryPlugin(testQueryClient())],
        stubs: dialogStubs,
      },
    })
    mounted.push(wrapper)
    return wrapper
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

    const wrapper = mountSkills('Admin')
    await flushPromises()

    const cards = wrapper.findAll('[data-skill]')
    expect(cards).toHaveLength(2)
    expect(cards[0]!.text()).toContain('delegated-artifact-qa')
    expect(cards[0]!.find('[data-shared-badge]').text()).toBe('Shared · Jules')
    expect(cards[0]!.find('[data-extra-copies]').text()).toContain('+ 2 thread copies')
    expect(cards[1]!.text()).toContain('web-research')
    expect(cards[1]!.find('[data-shared-badge]').text()).toBe('Shared · All agents')

    await cards[0]!.find('button').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-scope-switcher]').exists()).toBe(true)
    expect(wrapper.findAll('[data-scope-switch]')).toHaveLength(3)

    await wrapper.find('[data-scope-switch="sk-room-grp"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-wider-notice]').text()).toContain('Removing this thread copy will fall back to the shared library.')
    expect(wrapper.find('[data-matches-wider]').exists()).toBe(false)

    await wrapper.find('[data-scope-switch="sk-room-priv"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-matches-wider]').text()).toContain('Identical to wider copy')
    expect(wrapper.find('[data-remove-thread-copy]').exists()).toBe(true)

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

    const wrapper = mountSkills('Admin')
    await flushPromises()

    const agentSelect = wrapper.findAllComponents(Select).find((s) => s.find('[data-agent]').exists())
    expect(agentSelect).toBeDefined()
    expect(wrapper.find('[data-agent]').text()).toContain('Jules')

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

    agentSelect!.vm.$emit('update:modelValue', '__shared__')
    await flushPromises()

    const sharedCard = wrapper.find('[data-skill]')
    expect(sharedCard.find('[data-shared-badge]').text()).toBe('Shared · Atlas')

    await sharedCard.find('button').trigger('click')
    await flushPromises()
    await wrapper.find('[data-manage-sharing]').trigger('click')
    await flushPromises()

    await wrapper.find('[data-manage-all-agents]').trigger('click')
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

    const memberWrapper = mountSkills('Member')
    await flushPromises()
    const memberAgentSelect = memberWrapper.findAllComponents(Select).find((s) => s.find('[data-agent]').exists())
    memberAgentSelect!.vm.$emit('update:modelValue', '__shared__')
    await flushPromises()
    expect(memberWrapper.find('[data-import-open]').attributes('disabled')).toBeDefined()

    const adminWrapper = mountSkills('Admin')
    await flushPromises()
    const adminAgentSelect = adminWrapper.findAllComponents(Select).find((s) => s.find('[data-agent]').exists())
    adminAgentSelect!.vm.$emit('update:modelValue', '__shared__')
    await flushPromises()
    expect(adminWrapper.find('[data-import-open]').attributes('disabled')).toBeUndefined()

    await adminWrapper.find('[data-import-open]').trigger('click')
    await flushPromises()

    expect(adminWrapper.find('[data-import-scope]').exists()).toBe(false)
    expect(adminWrapper.find('[data-import-scope-badge]').text()).toContain('Shared library')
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

  it('creates a new skill via SkillCreateDialog and compares versions in SkillVersionDiff', async () => {
    const createdBodies: unknown[] = []
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input)
      if (url === '/api/agents') {
        return jsonResponse([{ id: 'jules', displayName: 'Jules' }])
      }
      if (url === '/api/rooms') {
        return jsonResponse([{ id: 'r1', name: 'General', agents: ['jules'], archivedAt: null }])
      }
      if (url === '/api/agents/jules/skills') {
        if (init?.method === 'POST') {
          createdBodies.push(JSON.parse(String(init.body)))
          return jsonResponse({ skillId: 'sk-created', name: 'release-check', version: 1 })
        }
        return jsonResponse({ skills: [row], hiddenCount: 0, bundled: [] })
      }
      if (url === '/api/skills/shared') {
        if (init?.method === 'POST') {
          createdBodies.push(JSON.parse(String(init.body)))
          return jsonResponse({ skillId: 'sk-shared-created', name: 'org-guide', version: 1 })
        }
        return jsonResponse({ skills: [], hiddenCount: 0, bundled: [] })
      }
      if (url.startsWith('/api/agents/jules/skills/changes')) {
        return jsonResponse({ changes: [], ready: [], unread: 0, newest: null })
      }
      if (url === '/api/skills/s1') {
        return jsonResponse({
          row,
          body: 'Line 1\nLine 2 updated',
          files: [{ path: 'run.sh', bytes: 14 }],
          history: [
            { changeId: 'c2', kind: 'Edited', by: 'Person', personName: 'Jeff', at: row.lastChangeAt, number: 2, undone: false, canUndo: true },
            { changeId: 'c1', kind: 'Created', by: 'Person', personName: 'Jeff', at: row.lastChangeAt, number: 1, undone: false, canUndo: false },
          ],
        })
      }
      if (url === '/api/skills/s1/versions/1') {
        return jsonResponse({
          number: 1,
          name: 'deploy-notes',
          description: 'Old description',
          body: 'Line 1\nLine 2 old',
          files: [{ path: 'run.sh', text: 'echo v1' }],
        })
      }
      if (url === '/api/skills/s1/versions/2') {
        return jsonResponse({
          number: 2,
          name: 'deploy-notes',
          description: 'New description',
          body: 'Line 1\nLine 2 updated',
          files: [{ path: 'run.sh', text: 'echo v2' }],
        })
      }
      return jsonResponse({})
    })
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mountSkills('Admin')
    await flushPromises()

    // Create a shared skill via New skill button
    await wrapper.get('[data-create-skill-open]').trigger('click')
    await flushPromises()

    await wrapper.get('[data-create-name]').setValue('org-guide')
    await wrapper.get('[data-create-description]').setValue('Org guidelines')
    await wrapper.get('[data-create-body]').setValue('1. Check tests.')
    await wrapper.get('[data-create-add-file]').trigger('click')
    await flushPromises()
    await wrapper.get('[data-create-file-path]').setValue('references/note.md')
    await wrapper.get('[data-create-file-text]').setValue('Hello ref')
    await wrapper.get('[data-create-submit]').element.closest('form')!.dispatchEvent(new Event('submit'))
    await flushPromises()

    expect(createdBodies.length).toBe(1)
    expect(createdBodies[0]).toMatchObject({
      name: 'org-guide',
      description: 'Org guidelines',
      body: '1. Check tests.',
      files: [{ path: 'references/note.md', text: 'Hello ref' }],
      sharedAgents: ['jules'],
    })

    // Open skill detail and compare versions v1 vs v2
    await wrapper.get('[data-skill] button').trigger('click')
    await flushPromises()

    await wrapper.get('[data-compare-version]').trigger('click')
    await vi.dynamicImportSettled()
    await flushPromises()

    const diff = wrapper.get('[data-version-diff]')
    expect(diff.text()).toContain('Old description')
    expect(diff.text()).toContain('New description')
    expect(diff.text()).toContain('Line 2 old')
    expect(diff.text()).toContain('Line 2 updated')
    expect(diff.text()).toContain('run.sh')
    expect(diff.text()).toContain('echo v1')
    expect(diff.text()).toContain('echo v2')
  })

  it('shows_usage_counts_and_high_friction_warning_badge_when_telemetry_present', async () => {
    const { wrapper } = await mountPage({
      'GET /api/agents/jules/skills': {
        status: 200,
        body: {
          skills: [
            { ...row, useCount: 4, frictionUseCount: 2, lastUsedAt: '2026-12-12T10:00:00Z' },
          ],
          hiddenCount: 0,
          bundled: [],
        },
      },
      'GET /api/skills/s1': {
        status: 200,
        body: detail({ useCount: 4, frictionUseCount: 2, lastUsedAt: '2026-12-12T10:00:00Z' }),
      },
    })

    expect(wrapper.get('[data-where]').text()).toContain('used 4×')
    expect(wrapper.get('[data-friction-badge]').text()).toContain('Needs review · 2/4 friction')

    await click('[data-skill] button')
    expect(document.querySelector('[data-skill-usage-summary]')!.textContent).toContain('Used 4×')
    expect(document.querySelector('[data-detail-friction-badge]')!.textContent).toContain('Needs review · 2/4 friction')
  })
})
