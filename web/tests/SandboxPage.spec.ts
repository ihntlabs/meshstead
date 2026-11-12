import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import SandboxPage from '@/features/admin/pages/SandboxPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

type View = { configured: boolean; reachable: boolean; imagePresent: boolean; warnings: string[]; problem: string | null }

async function mountPage(view: View) {
  const stub = stubApi({
    'GET /api/admin/sandbox': { status: 200, body: view },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(SandboxPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

describe('SandboxPage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('says_so_when_it_is_not_set_up', async () => {
    const { wrapper } = await mountPage({ configured: false, reachable: false, imagePresent: false, warnings: [], problem: null })

    expect(wrapper.get('[data-status]').text()).toBe("Not set up. Agents can't run commands or keep files until it is.")
    expect(wrapper.findAll('[data-warning]')).toHaveLength(0)
  })

  it('says_connected_when_it_reaches_and_the_image_is_there', async () => {
    const { wrapper } = await mountPage({ configured: true, reachable: true, imagePresent: true, warnings: [], problem: null })

    expect(wrapper.get('[data-status]').text()).toBe('Connected.')
  })

  it('says_so_when_the_image_is_missing', async () => {
    const { wrapper } = await mountPage({ configured: true, reachable: true, imagePresent: false, warnings: [], problem: null })

    expect(wrapper.get('[data-status]').text()).toBe('Connected, but the image agents run in is missing. Build it as the sandbox user (see the README).')
  })

  it('says_so_when_it_cannot_be_reached', async () => {
    const { wrapper } = await mountPage({ configured: true, reachable: false, imagePresent: false, warnings: [], problem: "The sandbox can't be reached." })

    expect(wrapper.get('[data-status]').text()).toBe("Can't be reached: The sandbox can't be reached.")
  })

  it('warnings_are_listed', async () => {
    const { wrapper } = await mountPage({
      configured: true,
      reachable: true,
      imagePresent: true,
      warnings: ['the memory limit is not enforced', 'the CPU limit is not enforced'],
      problem: null,
    })

    expect(wrapper.get('[data-status]').text()).toBe('Connected.')
    expect(wrapper.findAll('[data-warning]').map((p) => p.text())).toEqual(['the memory limit is not enforced', 'the CPU limit is not enforced'])
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/admin/sandbox': { status: 500, body: { title: 'The status could not be read.' } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    } satisfies Record<string, Route>)
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(SandboxPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('The status could not be read.')
    expect(wrapper.find('[data-status]').exists()).toBe(false)
  })
})
