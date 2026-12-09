import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import SkillsPage from '@/features/settings/pages/SkillsPage.vue'
import type { SkillRow } from '@/features/settings/skillsApi'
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

    const roomSelect = document.querySelector<HTMLSelectElement>('[data-import-room]')!
    roomSelect.value = 'r1'
    roomSelect.dispatchEvent(new Event('change'))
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
