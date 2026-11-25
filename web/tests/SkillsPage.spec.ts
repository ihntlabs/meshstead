import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import SkillsPage from '@/features/settings/pages/SkillsPage.vue'
import type { SkillRow } from '@/features/settings/skillsApi'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []
const row: SkillRow = {
  id: 's1', name: 'deploy-notes', description: 'How to write them', reach: 'room', roomName: null, private: true,
  version: 3, lastChangeAt: '2026-11-25T12:00:00Z', canShare: true, canDelete: true,
}
const detail = (over: Partial<SkillRow> = {}) => ({
  row: { ...row, ...over }, body: 'Use <script>alert(1)</script> never', note: '', files: [{ path: 'run.sh', bytes: 9 }],
  history: [{ changeId: 'c3', kind: 'Patched', by: 'Agent', personName: null, at: row.lastChangeAt, number: 3, undone: false, canUndo: false }],
})

async function mountPage(extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [{ id: 'jules', displayName: 'Jules' }] },
    'GET /api/agents/jules/skills': { status: 200, body: { skills: [row], hiddenCount: 2, bundled: [] } },
    'GET /api/skills/s1': { status: 200, body: detail() },
    'GET /api/skills/s1/versions/3': { status: 200, body: { number: 3, name: 'deploy-notes', description: 'd', body: 'b', files: [{ path: 'run.sh', text: 'echo hello' }] } },
    ...extra,
  })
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

  it('shows a body as text', async () => {
    await mountPage()
    await click('[data-skill] button')
    expect(document.querySelector('[data-body]')!.textContent).toContain('<script>')
    expect(document.querySelector('[data-body] script')).toBeNull()
  })

  it('offers no act the person may not do', async () => {
    await mountPage({ 'GET /api/skills/s1': { status: 200, body: detail({ canShare: false, canDelete: false }) } })
    await click('[data-skill] button')
    expect(document.querySelector('[data-share], [data-delete], [data-undo]')).toBeNull()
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
})
