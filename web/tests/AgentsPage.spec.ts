import { mount, flushPromises, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import AgentsPage from '@/features/admin/pages/AgentsPage.vue'
import { useSession } from '@/features/auth/store'
import { useChat } from '@/features/chat/store'
import { keys } from '@/shared/query/keys'
import { chooseOption, flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

// A signed-in person's chat store connects its hub; these specs are about the page, so the hub is a stand-in.
vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => ({ start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) })),
}))

/** The sandbox view of a current sandbox whose image can run containers. */
const capableSandbox = {
  configured: true,
  reachable: true,
  imagePresent: true,
  warnings: [],
  problem: null,
  network: { on: true, since: null, byName: null },
  machine: { memoryMb: 2048, totalMemoryMb: 0, imageHasContainers: true, containersSupported: true, guestCompose: false },
}

const carlos = { id: 'carlos', displayName: 'Carlos', role: 'Finds things out.', soul: '', provider: 'deepseek', model: 'deepseek-v4.1-flash', tools: ['web_fetch'], contextWindow: 64000, commandSeconds: 45 }

async function mountPage(models: { models: string[] | null; error?: string | null }) {
  const stub = stubApi({
    'GET /api/agents': { status: 200, body: [carlos] },
    'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
    'GET /api/admin/providers/deepseek/models': { status: 200, body: models },
    'GET /api/admin/tools': {
      status: 200,
      body: [
        { name: 'web_fetch', description: 'Read a web page.', effect: 'Read' },
        { name: 'list_clear', description: 'Delete a list.', effect: 'Destructive' },
      ],
    },
    'PUT /api/agents/carlos': { status: 204 },
    'GET /api/admin/soul-templates': { status: 200, body: [{ id: 'coder', title: 'Coder', summary: 'Writes and runs code.', suggestedTools: [], soul: 'You write careful code.' }] },
    'GET /api/agents/carlos/platform-prompt': { status: 200, body: { nameLine: 'You are Carlos.', blocks: [], tailExample: '', listeningExample: '' } },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/admin/sandbox': { status: 200, body: capableSandbox },
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(AgentsPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

const installedTools: Array<{ name: string; description: string; effect: string; note?: string | null; group?: string; automatic?: boolean }> = [
  { name: 'web_fetch', description: 'Read a web page.', effect: 'Read' },
  { name: 'list_clear', description: 'Delete a list.', effect: 'Destructive' },
  { name: 'calendar_read', description: 'Read the calendar.', effect: 'Read' },
]

/**
 * The page with a chosen tool catalog and agent, and a starter soul that suggests two of the tools. `deferProviders` holds the provider list
 * back (the app shell also reads the agent list, so that one cannot be held). Returns once the tool catalog and the starter souls have arrived
 * and, unless held back, the page has finished loading: the waits are on those states, not on a count of timer ticks.
 */
async function mountToolsPage(options: { tools?: typeof installedTools; agentTools?: string[]; deferProviders?: boolean } = {}) {
  const { tools = installedTools, agentTools = ['web_fetch'], deferProviders = false } = options
  const routes = {
    'GET /api/agents': { status: 200, body: [{ ...carlos, tools: agentTools }] },
    'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
    'GET /api/admin/providers/deepseek/models': { status: 200, body: { models: null } },
    'GET /api/admin/tools': { status: 200, body: tools },
    'PUT /api/agents/carlos': { status: 204 },
    'GET /api/admin/soul-templates': { status: 200, body: [{ id: 'coder', title: 'Coder', summary: 'Writes and runs code.', suggestedTools: ['list_clear', 'calendar_read'], soul: 'You write careful code.' }] },
    'GET /api/agents/carlos/platform-prompt': { status: 200, body: { nameLine: 'You are Carlos.', blocks: [], tailExample: '', listeningExample: '' } },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/admin/sandbox': { status: 200, body: capableSandbox },
  }
  const stub = deferProviders ? stubApiDeferred(routes, 'GET /api/admin/providers') : { ...stubApi(routes), release: () => {} }
  const pinia = createPinia()
  setActivePinia(pinia)
  const client = testQueryClient()
  const wrapper = mount(AgentsPage, { global: { plugins: [pinia, queryPlugin(client)] }, attachTo: document.body })
  await vi.waitFor(() => {
    expect(client.getQueryData(keys.tools.all())).toBeDefined()
    expect(client.getQueryData(keys.soulTemplates.all())).toBeDefined()
    if (!deferProviders) expect(wrapper.find('[aria-label="Loading tools"]').exists()).toBe(false)
  })
  const turnOnAll = () => wrapper.get('[data-tools-on-all]')
  const turnOffAll = () => wrapper.get('[data-tools-off-all]')
  const disabled = (button: ReturnType<typeof turnOnAll>) => (button.element as HTMLButtonElement).disabled
  const checked = () => installedTools.filter((t) => wrapper.find(`#agent-tool-${t.name}`).element?.getAttribute('aria-checked') === 'true').map((t) => t.name)
  const puts = () => stub.fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
  /** Submits the form and returns the tools that went to the server, and how many saves that made in all. */
  const savedTools = async () => {
    const before = puts().length
    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(puts().length).toBeGreaterThan(before))
    await flush() // a click that wrongly submitted the form would add its own save by now
    return { count: puts().length, tools: JSON.parse(puts().at(-1)![1]!.body as string).tools as string[] }
  }
  return { wrapper, ...stub, turnOnAll, turnOffAll, disabled, checked, savedTools }
}

const LINE =
  "Allows this agent to run containers inside its sandbox, which reduces host isolation (keep the host kernel updated). Changing this recreates the agent's sandboxes (preserving /workspace) and stops running containers immediately."
const TOO_OLD = 'Update the sandbox to enable containers.'
const NO_LABEL = 'The sandbox runtime image does not support containers; rebuild it to enable them.'
const UNREACHABLE = 'Sandbox is unreachable; containers cannot be enabled.'

const ada = { ...carlos, id: 'ada', displayName: 'Ada', containers: false }

/**
 * The agent form with Carlos holding the given container flag, over the given sandbox view (a route, so a failing status can be given too).
 * `second` adds Ada (flag off); `put` is what Carlos's and Ada's PUT answers; `deferred` holds one route back until `release(route)`.
 */
async function mountContainers(
  containers: boolean | undefined,
  sandbox: { status: number; body?: unknown } = { status: 200, body: capableSandbox },
  options: { second?: boolean; put?: { status: number; body?: unknown }; deferred?: string; agent?: typeof carlos } = {},
) {
  const { second = false, put = { status: 204 }, deferred, agent = carlos } = options
  const routes = {
    'GET /api/agents': { status: 200, body: [containers === undefined ? agent : { ...agent, containers }, ...(second ? [ada] : [])] },
    'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
    'GET /api/admin/providers/deepseek/models': { status: 200, body: { models: null } },
    'GET /api/admin/tools': { status: 200, body: [] },
    'PUT /api/agents/carlos': put,
    'PUT /api/agents/ada': { status: 204 },
    'GET /api/admin/soul-templates': { status: 200, body: [] },
    'GET /api/agents/carlos/platform-prompt': { status: 200, body: { nameLine: 'You are Carlos.', blocks: [], tailExample: '', listeningExample: '' } },
    'GET /api/agents/ada/platform-prompt': { status: 200, body: { nameLine: 'You are Ada.', blocks: [], tailExample: '', listeningExample: '' } },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/admin/sandbox': sandbox,
  }
  const stub = deferred ? stubApiDeferred(routes, deferred) : { ...stubApi(routes), release: (_route: { status: number; body?: unknown }) => {} }
  const pinia = createPinia()
  setActivePinia(pinia)
  const client = testQueryClient()
  const wrapper = mount(AgentsPage, { global: { plugins: [pinia, queryPlugin(client)] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  const box = () => wrapper.get('#agent-containers')
  const checked = () => box().element.getAttribute('aria-checked') === 'true'
  const disabled = () => (box().element as HTMLButtonElement).disabled
  /** Saves the form and returns the body the server got. */
  const save = async () => {
    const before = stub.fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').length
    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(stub.fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').length).toBeGreaterThan(before))
    await flush()
    return JSON.parse(stub.fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').at(-1)![1]!.body as string) as Record<string, unknown>
  }
  return { wrapper, client, ...stub, box, checked, disabled, save }
}

describe('AgentsPage containers', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('reviewing_its_chats_is_on_and_can_be_turned_off_for_an_agent_that_keeps_skills', async () => {
    const agent = { ...carlos, tools: ['skill_manage'] }
    const { wrapper, save } = await mountContainers(false, { status: 200, body: capableSandbox }, { agent })
    expect(wrapper.get('#agent-skill-review').attributes('aria-checked')).toBe('true')
    expect(await save()).not.toHaveProperty('skillReview')
    await wrapper.get('#agent-skill-review').trigger('click')
    expect((await save()).skillReview).toBe(false)
  })

  it('learns_from_chats_is_on_and_can_be_turned_off_for_an_agent_with_memory_search', async () => {
    const agent = { ...carlos, tools: ['memory_search'] }
    const { wrapper, save } = await mountContainers(false, { status: 200, body: capableSandbox }, { agent })
    expect(wrapper.get('#agent-learns').attributes('aria-checked')).toBe('true')
    expect(await save()).not.toHaveProperty('learns')
    await wrapper.get('#agent-learns').trigger('click')
    expect((await save()).learns).toBe(false)
  })

  it('under microVMs the containers box is always on and saving keeps the stored flag', async () => {
    const microvm = { ...capableSandbox, isolation: 'microvm', machine: { ...capableSandbox.machine, guestCompose: true } }
    const { wrapper, checked, disabled, save } = await mountContainers(false, { status: 200, body: microvm })

    expect(checked()).toBe(true)
    expect(disabled()).toBe(true)
    expect(wrapper.get('[data-containers-about]').text()).toBe('Always enabled when commands have sudo (microVM sandbox).')
    expect(wrapper.find('[data-containers-reason]').exists()).toBe(false)
    await wrapper.get('#agent-soul').setValue('# Carlos, edited')
    expect(await save()).not.toHaveProperty('containers')

    // The container backend: today's box.
    vi.unstubAllGlobals()
    const containers = await mountContainers(false, { status: 200, body: { ...capableSandbox, isolation: 'containers' } })
    expect(containers.checked()).toBe(false)
    expect(containers.disabled()).toBe(false)
  })

  it('the_checkbox_sends_containers_and_shows_the_line', async () => {
    const { wrapper, box, checked, disabled, save } = await mountContainers(false)

    expect(wrapper.get('[data-containers] label').text()).toBe('Allow containers in sandbox')
    expect(wrapper.get('[data-containers-about]').text()).toBe(LINE)
    expect(wrapper.find('[data-containers-reason]').exists()).toBe(false)
    expect(checked()).toBe(false)
    expect(disabled()).toBe(false)

    await box().trigger('click')
    expect((await save()).containers).toBe(true)
    // No dialog: ticking and saving is the whole of it.
    expect(document.querySelector('[role="alertdialog"], [role="dialog"]')).toBeNull()
  })

  it('unticking_sends_false', async () => {
    const { box, checked, save } = await mountContainers(true)

    expect(checked()).toBe(true)
    await box().trigger('click')
    expect((await save()).containers).toBe(false)
  })

  it('containers_is_sent_only_when_changed', async () => {
    const off = await mountContainers(false)
    // Saving something else leaves the flag out: another admin's change to it is not rewritten by this save.
    await off.wrapper.get('input#agent-role').setValue('Something else.')
    const unchangedOff = await off.save()
    expect(unchangedOff.role).toBe('Something else.')
    expect('containers' in unchangedOff).toBe(false)
    off.wrapper.unmount()

    const on = await mountContainers(true)
    expect('containers' in (await on.save())).toBe(false)
    on.wrapper.unmount()

    // Ticked and unticked again is no change either.
    const toggled = await mountContainers(false)
    await toggled.box().trigger('click')
    await toggled.box().trigger('click')
    expect('containers' in (await toggled.save())).toBe(false)
  })

  it('a_second_save_after_a_change_does_not_send_it_again', async () => {
    const { box, save } = await mountContainers(false)

    await box().trigger('click')
    expect((await save()).containers).toBe(true)
    // The saved value is now the loaded one.
    expect('containers' in (await save())).toBe(false)
  })

  it('a_new_agent_has_no_checkbox', async () => {
    const { wrapper } = await mountContainers(false)

    await wrapper.get('[data-open-add-agent]').trigger('click')
    await flush()
    document.querySelector<HTMLButtonElement>('[data-choose-agent-native]')!.click()
    await flush()

    expect(wrapper.find('#agent-containers').exists()).toBe(false)
  })

  it('the_checkbox_is_disabled_on_an_old_sandbox', async () => {
    // A sandbox from before the machine settings sends none; one that sends them with an older protocol says it does not support the flag. The
    // second is also on an image without the label: the server names the old sandbox first, and so does the form.
    for (const machine of [null, { ...capableSandbox.machine, containersSupported: false, imageHasContainers: false }]) {
      const { wrapper, disabled, checked } = await mountContainers(false, { status: 200, body: { ...capableSandbox, machine } })

      expect(disabled()).toBe(true)
      expect(checked()).toBe(false)
      expect(wrapper.get('[data-containers-reason]').text()).toBe(TOO_OLD)
      expect(wrapper.get('[data-containers-about]').text()).toBe(LINE)
      wrapper.unmount()
    }
  })

  it('the_checkbox_is_disabled_when_the_image_has_no_containers_label', async () => {
    const { wrapper, disabled } = await mountContainers(false, {
      status: 200,
      body: { ...capableSandbox, machine: { ...capableSandbox.machine, imageHasContainers: false } },
    })

    expect(disabled()).toBe(true)
    expect(wrapper.get('[data-containers-reason]').text()).toBe(NO_LABEL)
  })

  it('the_checkbox_is_disabled_when_the_sandbox_cannot_be_reached', async () => {
    for (const body of [
      { ...capableSandbox, reachable: false, imagePresent: false, machine: null, problem: "The sandbox can't be reached." },
      { ...capableSandbox, configured: false, reachable: false, imagePresent: false, machine: null },
    ]) {
      const { wrapper, disabled } = await mountContainers(false, { status: 200, body })

      expect(disabled()).toBe(true)
      expect(wrapper.get('[data-containers-reason]').text()).toBe(UNREACHABLE)
      wrapper.unmount()
    }
    // The status itself failing to load is as unreachable as a sandbox that does not answer.
    const failed = await mountContainers(false, { status: 500, body: { title: 'The status could not be read.' } })
    expect(failed.disabled()).toBe(true)
    expect(failed.wrapper.get('[data-containers-reason]').text()).toBe(UNREACHABLE)
  })

  it('an_agent_with_containers_on_can_always_be_unticked', async () => {
    // Turning them off never asks the sandbox (the server), so a sandbox that is down, old or unlabelled does not lock the box.
    const { wrapper, box, checked, disabled, save } = await mountContainers(true, {
      status: 200,
      body: { ...capableSandbox, reachable: false, imagePresent: false, machine: null, problem: "The sandbox can't be reached." },
    })

    expect(disabled()).toBe(false)
    expect(wrapper.find('[data-containers-reason]').exists()).toBe(false)
    await box().trigger('click')
    expect(checked()).toBe(false)
    // Still enabled after the change (only an agent that has them off is locked), and the save carries the untick.
    expect(disabled()).toBe(false)
    expect((await save()).containers).toBe(false)
  })

  it('another_agent_cannot_be_opened_while_a_save_is_on_its_way_and_its_box_is_its_own_after', async () => {
    const { wrapper, box, checked, save, release } = await mountContainers(false, undefined, { second: true, deferred: 'PUT /api/agents/carlos' })
    const ada = () => wrapper.findAll('button[aria-pressed]').find((b) => b.text().includes('Ada'))!

    await box().trigger('click')
    await wrapper.get('form').trigger('submit')
    await flush()
    expect((ada().element as HTMLButtonElement).disabled).toBe(true)
    release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()
    await ada().trigger('click')
    await flush()

    // Ada's box is hers: off, and a save that left it alone does not send it (it would otherwise send `false` over another admin's tick).
    expect(checked()).toBe(false)
    expect('containers' in (await save())).toBe(false)
    // And ticking it is a change from what Ada loaded with, so it is sent.
    await box().trigger('click')
    expect((await save()).containers).toBe(true)
  })

  it('a_ticked_box_whose_sandbox_goes_away_can_still_be_unticked', async () => {
    const { wrapper, client, box, checked, disabled, save } = await mountContainers(false)

    await box().trigger('click')
    // The status is read again (on focus) and now says the sandbox is down.
    client.setQueryData(keys.sandbox.status(), { ...capableSandbox, reachable: false, imagePresent: false, machine: null, problem: "The sandbox can't be reached." })
    await flush()

    expect(disabled()).toBe(false)
    expect(checked()).toBe(true)
    expect(wrapper.get('[data-containers-reason]').text()).toBe(UNREACHABLE)
    // The admin can go back to what it was and save their other edits.
    await box().trigger('click')
    await wrapper.get('input#agent-role').setValue('Something else.')
    const body = await save()
    expect(body.role).toBe('Something else.')
    expect('containers' in body).toBe(false)
  })

  it('an_unticked_box_whose_sandbox_goes_away_is_locked', async () => {
    const { wrapper, client, checked, disabled } = await mountContainers(false)
    expect(disabled()).toBe(false)

    client.setQueryData(keys.sandbox.status(), { ...capableSandbox, reachable: false, imagePresent: false, machine: null, problem: "The sandbox can't be reached." })
    await flush()

    expect(disabled()).toBe(true)
    expect(checked()).toBe(false)
    expect(wrapper.get('[data-containers-reason]').text()).toBe(UNREACHABLE)
  })

  it('the_box_waits_with_no_sentence_while_the_status_loads', async () => {
    const { wrapper, disabled, release } = await mountContainers(false, undefined, { deferred: 'GET /api/admin/sandbox' })

    expect(disabled()).toBe(true)
    expect(wrapper.find('[data-containers-reason]').exists()).toBe(false)

    release({ status: 200, body: capableSandbox })
    for (let i = 0; i < 4; i++) await flush()
    expect(disabled()).toBe(false)
  })

  it('a_refused_tick_is_shown_and_sent_again', async () => {
    const { wrapper, box, checked, save } = await mountContainers(false, undefined, { put: { status: 409, body: { title: UNREACHABLE } } })

    await box().trigger('click')
    expect((await save()).containers).toBe(true)
    await flush()

    // The server's sentence is shown as it is, and the box stays ticked.
    expect(wrapper.get('[data-save-error]').text()).toBe(UNREACHABLE)
    expect(checked()).toBe(true)
    // A failed save did not become the saved value: the next save asks again.
    expect((await save()).containers).toBe(true)
  })
})

describe('AgentsPage', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('offers_the_providers_models_and_flags_one_it_does_not_offer', async () => {
    const { wrapper, calls } = await mountPage({ models: ['deepseek-flash', 'deepseek-v4-pro'] })

    expect(calls).toContain('GET /api/admin/providers/deepseek/models')
    expect(wrapper.find('input#agent-model').exists()).toBe(false) // a choice, not free text
    expect(wrapper.text()).toContain("deepseek doesn't offer deepseek-v4.1-flash")
  })

  it('falls_back_to_typing_when_the_provider_cannot_be_asked', async () => {
    const { wrapper } = await mountPage({ models: null, error: 'HTTP 401: Your api key is invalid' })

    expect((wrapper.get('input#agent-model').element as HTMLInputElement).value).toBe('deepseek-v4.1-flash')
    expect(wrapper.text()).toContain('HTTP 401: Your api key is invalid')
  })

  /** The page with a second provider; both say they can't list models, so the model is typed. */
  async function mountTwoProviders() {
    const stub = stubApi({
      'GET /api/agents': { status: 200, body: [carlos] },
      'GET /api/admin/providers': { status: 200, body: ['deepseek', 'openrouter'] },
      'GET /api/admin/providers/deepseek/models': { status: 200, body: { models: null } },
      'GET /api/admin/providers/openrouter/models': { status: 200, body: { models: null } },
      'GET /api/admin/tools': { status: 200, body: [] },
      'PUT /api/agents/carlos': { status: 204 },
      'GET /api/admin/soul-templates': { status: 200, body: [] },
      'GET /api/agents/carlos/platform-prompt': { status: 200, body: { nameLine: 'You are Carlos.', blocks: [], tailExample: '', listeningExample: '' } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/admin/sandbox': { status: 200, body: capableSandbox },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:all(.*)*', component: { template: '<div />' } }],
    })
    const wrapper = mount(AgentsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()
    const pick = (name: string) => chooseOption(wrapper.get('#agent-provider').element, name)
    const model = () => (wrapper.get('input#agent-model').element as HTMLInputElement).value
    return { wrapper, pick, model, ...stub }
  }

  it('adds a backup and saves it', async () => {
    const { wrapper, fetchMock } = await mountTwoProviders()
    const addButton = () => wrapper.findAll('button').find((b) => b.text().includes('Add fallback'))
    await addButton()!.trigger('click')
    await chooseOption(wrapper.get('#agent-backup-provider-0').element, 'openrouter')
    await wrapper.get('input#agent-backup-model-0').setValue('some/other-model')

    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(true))

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string).fallbacks).toEqual([{ provider: 'openrouter', model: 'some/other-model' }])
    await addButton()!.trigger('click')
    expect(wrapper.findAll('[data-backup]')).toHaveLength(2)
    expect(addButton()).toBeUndefined()
  })

  it('configures_verification_gated_model_routing_and_validates_triggers', async () => {
    const { wrapper, fetchMock } = await mountTwoProviders()

    expect(wrapper.find('[data-model-routing-hint]').exists()).toBe(true)
    expect(wrapper.find('[data-model-routing]').exists()).toBe(false)

    // Configure decoupled escalation model WITHOUT adding any fallbacks.
    await chooseOption(wrapper.get('[data-escalation-provider]').element, 'openrouter')
    await wrapper.get('[data-escalation-model]').setValue('anthropic/claude-sonnet-4-6')

    expect(wrapper.find('[data-model-routing]').exists()).toBe(true)
    expect(wrapper.find('[data-model-routing-triggers]').exists()).toBe(false)

    await wrapper.get('[data-model-routing-enabled]').trigger('click')
    expect(wrapper.find('[data-model-routing-triggers]').exists()).toBe(true)
    expect(wrapper.get('[data-routing-classifier-link]').attributes('href')).toBe('/admin/agents?tab=capabilities')

    // Unchecking all triggers surfaces validation error and disables Save.
    await wrapper.get('[data-routing-high-effort]').trigger('click')
    await wrapper.get('[data-routing-doom-loop]').trigger('click')
    await wrapper.get('[data-routing-verification]').trigger('click')
    await wrapper.get('[data-routing-context-overflow]').trigger('click')
    await wrapper.get('[data-routing-complex-task]').trigger('click')

    expect(wrapper.find('[data-model-routing-error]').exists()).toBe(true)
    expect(wrapper.get('[data-save]').attributes('disabled')).toBeDefined()

    // Re-enable verification failure + high effort and save.
    await wrapper.get('[data-routing-high-effort]').trigger('click')
    await wrapper.get('[data-routing-verification]').trigger('click')
    expect(wrapper.find('[data-model-routing-error]').exists()).toBe(false)

    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(true))

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const saved = JSON.parse(put![1]!.body as string)
    expect(saved.fallbacks).toEqual([])
    expect(saved.escalationModel).toEqual({ provider: 'openrouter', model: 'anthropic/claude-sonnet-4-6' })
    expect(saved.modelRouting).toEqual({
      enabled: true,
      escalateOnHighEffort: true,
      escalateOnDoomLoop: false,
      escalateOnVerificationFailure: true,
      escalateOnContextOverflow: false,
      escalateOnComplexTask: false,
      useAdvisorBeforeEscalation: false,
    })

    // Adding and removing a fallback MUST NOT disable automatic escalation.
    await wrapper.get('[data-add-backup]').trigger('click')
    await chooseOption(wrapper.get('#agent-backup-provider-0').element, 'openrouter')
    await wrapper.get('input#agent-backup-model-0').setValue('fallback/model')
    await wrapper.get('button[aria-label="Remove fallback 1"]').trigger('click')
    expect(wrapper.find('[data-model-routing]').exists()).toBe(true)
    expect(wrapper.get('[data-model-routing-enabled]').attributes('aria-checked')).toBe('true')

    // Clearing escalation model disables automatic escalation and sends clearEscalationModel on save.
    await wrapper.get('[data-escalation-clear]').trigger('click')
    expect(wrapper.find('[data-model-routing]').exists()).toBe(false)
    expect(wrapper.find('[data-model-routing-hint]').exists()).toBe(true)

    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').length).toBeGreaterThan(1))
    const secondPut = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').at(-1)
    const cleared = JSON.parse(secondPut![1]!.body as string)
    expect(cleared.escalationModel).toBeNull()
    expect(cleared.clearEscalationModel).toBe(true)
  })

  it('consult_advisor_before_escalation_satisfies_trigger_validation_and_saves', async () => {
    const { wrapper, fetchMock } = await mountTwoProviders()

    expect(wrapper.find('[data-routing-advisor-before-escalation]').exists()).toBe(false)

    await chooseOption(wrapper.get('[data-escalation-provider]').element, 'openrouter')
    await wrapper.get('[data-escalation-model]').setValue('anthropic/claude-sonnet-4-6')
    await wrapper.get('[data-model-routing-enabled]').trigger('click')

    const advisorCheckbox = wrapper.get('[data-routing-advisor-before-escalation]')
    const advisorRow = advisorCheckbox.element.closest('label')!
    expect(advisorRow.textContent).toContain('Consult advisor before escalating')
    expect(advisorCheckbox.attributes('aria-checked')).toBe('false')

    // Uncheck the other 5 triggers so advisor consultation is the only selected option.
    await wrapper.get('[data-routing-high-effort]').trigger('click')
    await wrapper.get('[data-routing-doom-loop]').trigger('click')
    await wrapper.get('[data-routing-verification]').trigger('click')
    await wrapper.get('[data-routing-context-overflow]').trigger('click')
    await wrapper.get('[data-routing-complex-task]').trigger('click')
    expect(wrapper.find('[data-model-routing-error]').exists()).toBe(true)
    expect(wrapper.get('[data-save]').attributes('disabled')).toBeDefined()

    await advisorCheckbox.trigger('click')
    expect(advisorCheckbox.attributes('aria-checked')).toBe('true')
    expect(wrapper.find('[data-model-routing-error]').exists()).toBe(false)
    expect(wrapper.get('[data-save]').attributes('disabled')).toBeUndefined()

    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(true))

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const saved = JSON.parse(put![1]!.body as string)
    expect(saved.modelRouting).toEqual({
      enabled: true,
      escalateOnHighEffort: false,
      escalateOnDoomLoop: false,
      escalateOnVerificationFailure: false,
      escalateOnContextOverflow: false,
      escalateOnComplexTask: false,
      useAdvisorBeforeEscalation: true,
    })
  })

  it('changing_the_provider_clears_the_model', async () => {
    const { wrapper, pick, model } = await mountTwoProviders()
    expect(model()).toBe('deepseek-v4.1-flash')

    await pick('openrouter')

    expect(model()).toBe('')
    expect(wrapper.get('[data-save]').attributes('disabled')).toBeDefined()
  })

  it('changing_back_restores_the_saved_model', async () => {
    const { wrapper, pick, model } = await mountTwoProviders()
    await pick('openrouter')
    await wrapper.get('input#agent-model').setValue('some/other-model')

    await pick('deepseek')

    expect(model()).toBe('deepseek-v4.1-flash')
    expect(wrapper.find('[data-save-bar]').exists()).toBe(false) // nothing unsaved again
  })

  it('picking_the_same_provider_again_keeps_the_typed_model', async () => {
    const { wrapper, pick, model } = await mountTwoProviders()
    await wrapper.get('input#agent-model').setValue('deepseek-v4-pro')
    await pick('deepseek')
    expect(model()).toBe('deepseek-v4-pro')
  })

  it('a_model_typed_before_the_providers_arrive_is_kept', async () => {
    const { wrapper, release } = await mountToolsPage({ deferProviders: true })
    await wrapper.get('[data-open-add-agent]').trigger('click')
    await flush()
    document.querySelector<HTMLButtonElement>('[data-choose-agent-native]')!.click()
    await flush()
    await wrapper.get('input#agent-model').setValue('typed-early')

    release({ status: 200, body: ['deepseek'] })
    for (let i = 0; i < 6; i++) await flush()

    expect((wrapper.get('input#agent-model').element as HTMLInputElement).value).toBe('typed-early')
  })

  it('a_new_agent_is_created_not_updated', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })
    fetchMock.mockImplementation(async (url: RequestInfo | URL, init?: RequestInit) =>
      init?.method === 'POST' && String(url) === '/api/agents' ? new Response(null, { status: 201 }) : new Response(JSON.stringify([carlos]), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    )
    await wrapper.get('[data-open-add-agent]').trigger('click')
    await flush()
    document.querySelector<HTMLButtonElement>('[data-choose-agent-native]')!.click()
    await flush()
    await wrapper.get('input#agent-id').setValue('ada')
    await wrapper.get('input#agent-model').setValue('deepseek-flash')
    await wrapper.get('form').trigger('submit')
    await flush()

    const calls = fetchMock.mock.calls.map(([url, init]) => `${init?.method ?? 'GET'} ${url}`)
    expect(calls).toContain('POST /api/agents')
    expect(calls.some((c) => c.startsWith('PUT '))).toBe(false)
  })

  it('ticks_the_agents_tools_and_saves_them_sorted', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })

    expect(wrapper.get('#agent-tool-web_fetch').attributes('aria-checked')).toBe('true')
    expect(wrapper.get('#agent-tool-list_clear').attributes('aria-checked')).toBe('false')
    await wrapper.get('#agent-tool-list_clear').trigger('click')

    await wrapper.get('form').trigger('submit')
    await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const body = JSON.parse(put![1]!.body as string)
    expect(body.tools).toEqual(['list_clear', 'web_fetch'])
    expect(body.contextWindow).toBe(64000)
    expect(wrapper.text()).toContain('requires approval')
  })

  it('a_tools_note_is_shown_under_its_name', async () => {
    const note = 'Not set up yet: an admin can choose a search service on the Providers page.'
    const { wrapper, checked } = await mountToolsPage({
      tools: [...installedTools, { name: 'web_search', description: 'Searches the web.', effect: 'Read', note }],
    })

    const row = wrapper.get('#agent-tool-web_search').element.closest('label')!
    expect(row.querySelector('[data-tool-note]')!.textContent).toBe(note)
    // Under the name, with the tool still tickable: the tick takes effect once search is set up.
    const text = row.textContent!
    expect(text.indexOf('web_search')).toBeLessThan(text.indexOf('Searches the web.'))
    expect(text.indexOf('Searches the web.')).toBeLessThan(text.indexOf(note))
    expect(wrapper.get('#agent-tool-web_search').attributes('disabled')).toBeUndefined()
    await wrapper.get('#agent-tool-web_search').trigger('click')
    expect(checked()).toEqual(['web_fetch'])
    expect(wrapper.get('#agent-tool-web_search').attributes('aria-checked')).toBe('true')
    // The control: a tool with no note, or a null one, shows none.
    expect(wrapper.get('#agent-tool-web_fetch').element.closest('label')!.querySelector('[data-tool-note]')).toBeNull()
    expect(wrapper.findAll('[data-tool-note]')).toHaveLength(1)
  })

  it('a_null_note_shows_nothing', async () => {
    const { wrapper } = await mountToolsPage({ tools: [{ name: 'web_search', description: 'Searches the web.', effect: 'Read', note: null }] })

    expect(wrapper.find('[data-tool-note]').exists()).toBe(false)
  })

  it('turn_on_all_turns_on_every_tool_including_ones_that_ask_first_and_saving_sends_them_sorted', async () => {
    const { wrapper, turnOnAll, checked, savedTools } = await mountToolsPage()
    expect(checked()).toEqual(['web_fetch'])

    await turnOnAll().trigger('click')

    expect(checked()).toEqual(['web_fetch', 'list_clear', 'calendar_read'])
    // The tool that asks first is on, and still carries its label.
    const destructive = wrapper.get('#agent-tool-list_clear')
    expect(destructive.attributes('aria-checked')).toBe('true')
    expect(destructive.element.closest('label')!.textContent).toContain('requires approval')
    const saved = await savedTools()
    expect(saved.count).toBe(1) // the click only turned tools on; it did not submit the form
    expect(saved.tools).toEqual(['calendar_read', 'list_clear', 'web_fetch'])
  })

  it('turn_on_all_adds_to_the_list_and_keeps_a_held_tool_that_is_no_longer_installed', async () => {
    const { turnOnAll, checked, savedTools } = await mountToolsPage({ agentTools: ['retired_tool', 'web_fetch'] })

    await turnOnAll().trigger('click')

    expect(checked()).toEqual(['web_fetch', 'list_clear', 'calendar_read'])
    const saved = await savedTools()
    expect(saved.tools).toEqual(['calendar_read', 'list_clear', 'retired_tool', 'web_fetch'])
  })

  it('tools_stand_in_groups_with_counts_and_a_switch_and_automatic_ones_are_not_shown', async () => {
    const { wrapper, savedTools } = await mountToolsPage({
      agentTools: ['artifact_read', 'memory_save', 'retired_tool'],
      tools: [
        { name: 'artifact_read', description: 'Always.', effect: 'Read', group: 'Basics', automatic: true },
        { name: 'ha_lights', description: 'Lights.', effect: 'Write', group: 'Home Assistant' },
        { name: 'memory_save', description: 'Save.', effect: 'Write', group: 'Memory' },
        { name: 'memory_search', description: 'Search.', effect: 'Read', group: 'Memory' },
        { name: 'terminal', description: 'Run.', effect: 'Write', group: 'Workspace' },
      ],
    })
    const groups = () => wrapper.findAll('[data-tool-group]')
    expect(groups().map((g) => g.attributes('data-tool-group'))).toEqual(['Workspace', 'Memory', 'Home Assistant'])
    const memory = () => wrapper.get('[data-tool-group="Memory"]')
    expect(memory().get('[data-group-count]').text()).toBe('1 of 2 on')
    expect(memory().get('[data-group-open]').attributes('aria-expanded')).toBe('false')
    await memory().get('[data-group-open]').trigger('click')
    expect(memory().get('[data-group-open]').attributes('aria-expanded')).toBe('true')
    expect(wrapper.find('#agent-tool-artifact_read').exists()).toBe(false)

    await memory().get('[data-group-switch]').trigger('click')
    expect(memory().get('[data-group-count]').text()).toBe('2 of 2 on')
    await wrapper.get('[data-uninstalled] button').trigger('click')
    expect((await savedTools()).tools).toEqual(['artifact_read', 'memory_save', 'memory_search'])
    await memory().get('[data-group-switch]').trigger('click')
    await wrapper.get('[data-tools-on-all]').trigger('click')
    await wrapper.get('[data-tools-off-all]').trigger('click')
    expect((await savedTools()).tools).toEqual(['artifact_read'])
  })

  it('turn_off_all_clears_every_tool_and_saving_sends_none', async () => {
    const { turnOffAll, checked, savedTools } = await mountToolsPage({ agentTools: ['web_fetch', 'list_clear'] })
    expect(checked()).toEqual(['web_fetch', 'list_clear'])

    await turnOffAll().trigger('click')

    expect(checked()).toEqual([])
    const saved = await savedTools()
    expect(saved.count).toBe(1)
    expect(saved.tools).toEqual([])
  })

  it('both_buttons_are_named_and_can_be_reached_by_keyboard', async () => {
    const { wrapper, turnOnAll, turnOffAll } = await mountToolsPage()
    const group = wrapper.get('[role=group][aria-label="All tools"]')

    expect(group.findAll('button').map((b) => b.text())).toEqual(['Turn on all', 'Turn off all'])
    for (const button of [turnOnAll(), turnOffAll()]) {
      expect(button.attributes('type')).toBe('button')
      expect(button.attributes('tabindex')).toBeUndefined() // a native button, so Tab and Enter work as they do everywhere else
    }
  })

  it('a_button_that_disables_itself_hands_the_keyboard_focus_to_the_other_one', async () => {
    const { turnOnAll, turnOffAll } = await mountToolsPage()

    ;(turnOnAll().element as HTMLButtonElement).focus()
    await turnOnAll().trigger('click') // every tool is on now, so this button is disabled
    await vi.waitFor(() => expect(document.activeElement).toBe(turnOffAll().element))

    await turnOffAll().trigger('click') // none is on now, so this one is disabled
    await vi.waitFor(() => expect(document.activeElement).toBe(turnOnAll().element))
  })

  it('the_buttons_wait_while_the_page_is_still_loading', async () => {
    // The tools have arrived, but the provider list has not: the tool list is still a skeleton.
    const { wrapper, turnOnAll, turnOffAll, disabled, checked, release } = await mountToolsPage({ deferProviders: true })
    expect(wrapper.find('[aria-label="Loading tools"]').exists()).toBe(true)
    expect(disabled(turnOnAll())).toBe(true)
    expect(disabled(turnOffAll())).toBe(true)

    release({ status: 200, body: ['deepseek'] })
    await vi.waitFor(() => expect(wrapper.find('[aria-label="Loading tools"]').exists()).toBe(false))

    expect(checked()).toEqual(['web_fetch'])
    expect(disabled(turnOnAll())).toBe(false)
    expect(disabled(turnOffAll())).toBe(false)
  })

  it('turn_off_all_waits_while_loading_even_when_tools_are_already_on_the_form', async () => {
    // The soul picker loads on its own, so a person can turn its suggested tools on while the page still loads. Then the form holds tools
    // and only the loading state keeps 'Turn off all' from working on a half-loaded page.
    const { wrapper, turnOnAll, turnOffAll, disabled, release } = await mountToolsPage({ deferProviders: true })
    await wrapper.get('[data-browse-soul-templates]').trigger('click')
    await wrapper.get('[data-use-soul]').trigger('click')
    await wrapper.get('[data-turn-on]').trigger('click')
    expect(wrapper.find('[aria-label="Loading tools"]').exists()).toBe(true)
    expect(disabled(turnOnAll())).toBe(true)
    expect(disabled(turnOffAll())).toBe(true)

    release({ status: 200, body: ['deepseek'] })
    await vi.waitFor(() => expect(disabled(turnOffAll())).toBe(false))
    expect(wrapper.find('[aria-label="Loading tools"]').exists()).toBe(false)
  })

  it('the_buttons_are_disabled_when_no_tools_are_installed', async () => {
    // The agent still lists a tool by name, but nothing is installed to turn on or off.
    const { wrapper, turnOnAll, turnOffAll, disabled } = await mountToolsPage({ tools: [], agentTools: ['web_fetch'] })

    expect(wrapper.text()).toContain('No tools are installed.')
    expect(disabled(turnOnAll())).toBe(true)
    expect(disabled(turnOffAll())).toBe(true)
  })

  it('turn_on_all_is_disabled_when_all_are_on_and_turn_off_all_when_none_are', async () => {
    const { turnOnAll, turnOffAll, disabled } = await mountToolsPage()

    // Some on: both work.
    expect(disabled(turnOnAll())).toBe(false)
    expect(disabled(turnOffAll())).toBe(false)

    await turnOnAll().trigger('click')
    expect(disabled(turnOnAll())).toBe(true)
    expect(disabled(turnOffAll())).toBe(false)

    await turnOffAll().trigger('click')
    expect(disabled(turnOnAll())).toBe(false)
    expect(disabled(turnOffAll())).toBe(true)
  })

  it('the_soul_pickers_turn_on_and_the_manual_toggles_still_work_after_turning_all_off_and_on', async () => {
    const { wrapper, turnOnAll, turnOffAll, disabled, checked, savedTools } = await mountToolsPage()
    const toggle = (name: string) => wrapper.get(`#agent-tool-${name}`).trigger('click')

    await turnOffAll().trigger('click')
    // The soul's suggested tools go on next to nothing, in the picker's own way.
    await wrapper.get('[data-browse-soul-templates]').trigger('click')
    await wrapper.get('[data-use-soul]').trigger('click')
    await wrapper.get('[data-turn-on]').trigger('click')
    expect(checked()).toEqual(['list_clear', 'calendar_read'])
    // Two of three are on: turning on all is still possible, and so is turning off.
    expect(disabled(turnOnAll())).toBe(false)
    expect(disabled(turnOffAll())).toBe(false)

    // A manual toggle completes the set, and the buttons follow.
    await toggle('web_fetch')
    expect(checked()).toEqual(['web_fetch', 'list_clear', 'calendar_read'])
    expect(disabled(turnOnAll())).toBe(true)
    expect(wrapper.find('[data-turn-on]').exists()).toBe(false) // nothing left for the picker to suggest

    // Toggling one off brings 'Turn on all' back; using it adds the one tool without doubling the rest.
    await toggle('list_clear')
    expect(checked()).toEqual(['web_fetch', 'calendar_read'])
    expect(disabled(turnOnAll())).toBe(false)
    await turnOnAll().trigger('click')
    expect(checked()).toEqual(['web_fetch', 'list_clear', 'calendar_read'])

    // Toggling off after 'Turn on all' removes exactly that tool, and the picker offers it again.
    await toggle('calendar_read')
    expect(checked()).toEqual(['web_fetch', 'list_clear'])
    expect(wrapper.find('[data-turn-on]').exists()).toBe(true)
    await wrapper.get('[data-turn-on]').trigger('click')

    const saved = await savedTools()
    expect(saved.tools).toEqual(['calendar_read', 'list_clear', 'web_fetch'])
  })

  it('an_empty_context_window_is_sent_as_null', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })

    await wrapper.get('input#agent-context-window').setValue('')
    await wrapper.get('form').trigger('submit')
    await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const body = JSON.parse(put![1]!.body as string)
    expect(body.contextWindow).toBeNull()
  })

  it('command_time_is_sent_when_set_and_null_when_empty', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })
    const lastPut = () => fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').at(-1)!

    await wrapper.get('[data-command-seconds]').setValue('300')
    await wrapper.get('form').trigger('submit')
    await flush()
    let body = JSON.parse(lastPut()[1]!.body as string)
    expect(body.commandSeconds).toBe(300)

    await wrapper.get('[data-command-seconds]').setValue('')
    await wrapper.get('form').trigger('submit')
    await flush()
    body = JSON.parse(lastPut()[1]!.body as string)
    expect(body.commandSeconds).toBeNull()
  })

  it('a_command_time_outside_30_to_600_cannot_be_saved', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })

    for (const bad of ['29', '601']) {
      await wrapper.get('[data-command-seconds]').setValue(bad)
      expect(wrapper.text()).toContain('Between 30 and 600.')
      expect((wrapper.get('button[type=submit]').element as HTMLButtonElement).disabled).toBe(true)
    }
    // Submitting anyway (Enter in a field) still saves nothing.
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)

    await wrapper.get('[data-command-seconds]').setValue('300')
    expect(wrapper.text()).not.toContain('Between 30 and 600.')
    expect((wrapper.get('button[type=submit]').element as HTMLButtonElement).disabled).toBe(false)
  })

  it('an_agents_command_time_is_shown_when_editing', async () => {
    const { wrapper } = await mountPage({ models: null })

    expect((wrapper.get('[data-command-seconds]').element as HTMLInputElement).value).toBe('45')
  })

  it('an_agents_role_is_shown_when_editing', async () => {
    const { wrapper } = await mountPage({ models: null })

    expect((wrapper.get('input#agent-role').element as HTMLInputElement).value).toBe('Finds things out.')
    expect(wrapper.get('label[for=agent-role]').text()).toBe('Role')
    expect(wrapper.get('input#agent-role').attributes('maxlength')).toBe('160')
    expect(wrapper.text()).toContain(
      "Short description of this agent's role, shared with other agents in rooms. Optional.",
    )
    // One line: an input, not a textarea.
    expect(wrapper.get('#agent-role').element.tagName).toBe('INPUT')
  })

  it('a_role_is_sent_on_create_and_update', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })
    const lastWith = (method: string) => fetchMock.mock.calls.filter(([, init]) => init?.method === method).at(-1)!

    // The page does not trim: the server does.
    await wrapper.get('input#agent-role').setValue('  Reads the docs.  ')
    await wrapper.get('form').trigger('submit')
    await flush()
    expect(JSON.parse(lastWith('PUT')[1]!.body as string).role).toBe('  Reads the docs.  ')

    fetchMock.mockImplementation(async (url: RequestInfo | URL, init?: RequestInit) =>
      init?.method === 'POST' && String(url) === '/api/agents' ? new Response(null, { status: 201 }) : new Response(JSON.stringify([carlos]), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    )
    await wrapper.get('[data-open-add-agent]').trigger('click')
    await flush()
    document.querySelector<HTMLButtonElement>('[data-choose-agent-native]')!.click()
    await flush()
    expect((wrapper.get('input#agent-role').element as HTMLInputElement).value).toBe('')
    await wrapper.get('input#agent-id').setValue('ada')
    await wrapper.get('input#agent-role').setValue('  Keeps the lists.  ')
    await wrapper.get('input#agent-model').setValue('deepseek-flash')
    await wrapper.get('form').trigger('submit')
    await flush()
    expect(JSON.parse(lastWith('POST')[1]!.body as string).role).toBe('  Keeps the lists.  ')
  })

  it('saving_an_agent_edited_for_another_reason_keeps_its_role', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })

    // Only the context window is touched; the role is not.
    await wrapper.get('input#agent-context-window').setValue('48000')
    await wrapper.get('form').trigger('submit')
    await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    const body = JSON.parse(put![1]!.body as string)
    expect(body.contextWindow).toBe(48000)
    expect(body.role).toBe('Finds things out.')
  })

  it('an_agent_with_no_role_in_the_list_is_saved_with_an_empty_one', async () => {
    const { role: _role, ...noRole } = carlos
    stubApi({
      'GET /api/agents': { status: 200, body: [noRole] },
      'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
      'GET /api/admin/providers/deepseek/models': { status: 200, body: { models: null } },
      'GET /api/admin/tools': { status: 200, body: [] },
      'GET /api/admin/soul-templates': { status: 200, body: [] },
      'GET /api/agents/carlos/platform-prompt': { status: 200, body: { nameLine: '', blocks: [], tailExample: '', listeningExample: '' } },
      'PUT /api/agents/carlos': { status: 204 },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
    })
    const fetchMock = vi.mocked(globalThis.fetch)
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:all(.*)*', component: { template: '<div />' } }],
    })
    const wrapper = mount(AgentsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect((wrapper.get('input#agent-role').element as HTMLInputElement).value).toBe('')
    await wrapper.get('form').trigger('submit')
    await flush()
    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(JSON.parse(put![1]!.body as string).role).toBe('')
  })

  it('a_role_the_server_refuses_shows_its_message', async () => {
    const { wrapper, fetchMock } = await mountPage({ models: null })
    fetchMock.mockImplementation(async (_url: RequestInfo | URL, init?: RequestInit) =>
      init?.method === 'PUT'
        ? new Response(JSON.stringify({ title: 'A role is one line of up to 160 characters.' }), { status: 400, headers: { 'Content-Type': 'application/problem+json' } })
        : new Response(JSON.stringify([carlos]), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    )

    await wrapper.get('form').trigger('submit')
    await flush()
    await flush()

    expect(wrapper.get('[data-save-error]').text()).toBe('A role is one line of up to 160 characters.')
  })

  it('picking_a_template_fills_a_blank_role_and_keeps_a_written_one', async () => {
    const { wrapper } = await mountPage({ models: null })
    const role = () => (wrapper.get('input#agent-role').element as HTMLInputElement).value
    const useCoder = async () => {
      if (!wrapper.find('[data-soul-templates-panel]').exists()) {
        await wrapper.get('[data-browse-soul-templates]').trigger('click')
      }
      await wrapper.get('[data-use-soul]').trigger('click')
      await flush()
    }
    const confirmReplace = async () => {
      // When the persona is written, the picker asks first; the dialog teleports to the body.
      const button = document.querySelector('[data-replace]') as HTMLButtonElement | null
      button?.click()
      await flush()
      return button
    }

    // A written role is kept. (The persona is empty here, so the first pick applies without asking.)
    expect(role()).toBe('Finds things out.')
    await useCoder()
    await confirmReplace()
    expect(role()).toBe('Finds things out.')

    // A role of only spaces counts as blank and is filled with the template's summary. The persona is written by now, so the picker asks.
    await wrapper.get('input#agent-role').setValue('   ')
    await useCoder()
    expect(await confirmReplace()).not.toBeNull()
    expect(role()).toBe('Writes and runs code.')
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/agents': { status: 500, body: { title: 'The list could not be read.' } },
      'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
      'GET /api/admin/tools': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    // The app shell loads this same directory itself; give it one already so only the page's load can fail.
    useChat().rooms = [{ id: 'r0', kind: 'Private', name: 'A room', agents: [], people: [], owner: null, canManage: false, archivedAt: null, archivedBy: null }]
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:all(.*)*', component: { template: '<div />' } }],
    })
    const wrapper = mount(AgentsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-error]').text()).toBe('The list could not be read.')
    expect(wrapper.text()).not.toContain(carlos.displayName) // no agent chip, not an empty list dressed up as loaded
  })
})

describe('AgentsPage unsaved changes', () => {
  const mounted: VueWrapper[] = []
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    vi.unstubAllGlobals()
  })
  const ada = { ...carlos, id: 'ada', displayName: 'Ada' }
  const chip = (wrapper: VueWrapper, name: string) => wrapper.findAll('button[aria-pressed]').find((b) => b.text().includes(name))!
  const name = (wrapper: VueWrapper) => (wrapper.get('input#agent-name').element as HTMLInputElement).value
  const press = async (selector: string) => {
    document.querySelector<HTMLElement>(selector)!.click()
    for (let i = 0; i < 4; i++) await flush()
  }

  async function mountRouted(deferPut = false) {
    const routes = {
      'GET /api/agents': { status: 200, body: [carlos, ada] },
      'GET /api/admin/providers': { status: 200, body: ['deepseek'] },
      'GET /api/admin/providers/deepseek/models': { status: 200, body: { models: null } },
      'GET /api/admin/tools': { status: 200, body: installedTools },
      'PUT /api/agents/carlos': { status: 204 },
      'GET /api/admin/soul-templates': { status: 200, body: [] },
      'GET /api/agents/carlos/platform-prompt': { status: 200, body: { nameLine: '', blocks: [], tailExample: '', listeningExample: '' } },
      'GET /api/agents/ada/platform-prompt': { status: 200, body: { nameLine: '', blocks: [], tailExample: '', listeningExample: '' } },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/skills/unread': { status: 200, body: [] },
      'GET /api/admin/sandbox': { status: 200, body: capableSandbox },
    }
    const stub = deferPut ? stubApiDeferred(routes, 'PUT /api/agents/carlos') : { ...stubApi(routes), release: (_r: { status: number; body?: unknown }) => {} }
    const pinia = createPinia()
    setActivePinia(pinia)
    useSession().me = { personId: 'p1', displayName: 'Owner', role: 'Admin', orgName: 'Home' }
    const client = testQueryClient()
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/agents', component: AgentsPage }, { path: '/:rest(.*)*', component: { template: '<p>elsewhere</p>' } }] })
    await router.push('/agents')
    const wrapper = mount({ template: '<RouterView />' }, { global: { plugins: [pinia, router, queryPlugin(client)] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 6; i++) await flush()
    return { wrapper, router, client, ...stub }
  }

  it('a_change_shows_the_bar_and_discard_takes_it_back', async () => {
    const { wrapper } = await mountRouted()
    expect(wrapper.find('[data-save-bar]').exists()).toBe(false)
    await wrapper.get('#agent-tool-list_clear').trigger('click')
    expect(wrapper.get('[data-save-bar]').text()).toContain('Unsaved changes')
    await wrapper.get('[data-discard]').trigger('click')
    expect(wrapper.find('[data-save-bar]').exists()).toBe(false)
    expect(wrapper.get('#agent-tool-list_clear').attributes('aria-checked')).toBe('false')
  })

  it('a_refetch_neither_resets_nor_marks_the_form', async () => {
    const { wrapper, client } = await mountRouted()
    client.setQueryData(keys.agents.all(), [{ ...carlos, displayName: 'Renamed elsewhere' }, ada])
    await flush()
    expect(wrapper.find('[data-save-bar]').exists()).toBe(false)
    await wrapper.get('input#agent-name').setValue('Mine')
    client.setQueryData(keys.agents.all(), [{ ...carlos, displayName: 'Again' }, ada])
    await flush()
    expect(name(wrapper)).toBe('Mine')
  })

  it('leaving_while_a_save_is_on_its_way_waits_for_it_and_asks_about_what_is_unsaved_then', async () => {
    const { wrapper, router, release } = await mountRouted(true)
    await wrapper.get('input#agent-name').setValue('Sent')
    await wrapper.get('form').trigger('submit')
    await flush()
    await wrapper.get('input#agent-name').setValue('Carlos')
    const leaving = router.push('/elsewhere')
    for (let i = 0; i < 4; i++) await flush()
    expect(document.querySelector('[data-leave]')).toBeNull()
    release({ status: 204 })
    for (let i = 0; i < 6; i++) await flush()
    await press('[data-keep-editing]')
    await leaving
    expect(router.currentRoute.value.path).toBe('/agents')
  })

  it('a_number_put_back_is_no_change_and_a_refused_save_put_back_can_be_discarded', async () => {
    const { wrapper, fetchMock } = await mountRouted()
    await wrapper.get('input#agent-context-window').setValue('1234')
    await wrapper.get('input#agent-context-window').setValue('64000')
    expect(wrapper.find('[data-save-bar]').exists()).toBe(false)
    fetchMock.mockImplementationOnce(async () => new Response(JSON.stringify({ title: 'No.' }), { status: 400, headers: { 'Content-Type': 'application/problem+json' } }))
    await wrapper.get('input#agent-name').setValue('Mine')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.get('[data-save-error]').text()).toBe('No.')
    await wrapper.get('input#agent-name').setValue('Carlos')
    await wrapper.get('[data-discard]').trigger('click')
    expect(wrapper.find('[data-save-bar]').exists()).toBe(false)
  })

  it('what_is_typed_while_a_save_is_on_its_way_stays_unsaved', async () => {
    const { wrapper, release } = await mountRouted(true)
    await wrapper.get('input#agent-name').setValue('Sent')
    await wrapper.get('form').trigger('submit')
    await flush()
    await wrapper.get('input#agent-name').setValue('Typed after')
    release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.get('[data-save-bar]').text()).toContain('Unsaved changes')
    await wrapper.get('[data-discard]').trigger('click')
    expect(name(wrapper)).toBe('Sent')
  })

  it('switching_agents_or_leaving_the_page_with_a_change_asks_first', async () => {
    const { wrapper, router } = await mountRouted()
    await wrapper.get('input#agent-name').setValue('Mine')

    await chip(wrapper, 'Ada').trigger('click')
    await flush()
    await press('[data-keep-editing]')
    expect(name(wrapper)).toBe('Mine')

    const leaving = router.push('/elsewhere')
    for (let i = 0; i < 4; i++) await flush()
    await press('[data-keep-editing]')
    await leaving
    expect(router.currentRoute.value.path).toBe('/agents')

    await chip(wrapper, 'Ada').trigger('click')
    await flush()
    await press('[data-leave]')
    expect(name(wrapper)).toBe('Ada')
    expect(wrapper.find('[data-save-bar]').exists()).toBe(false)
    await router.push('/elsewhere')
    expect(router.currentRoute.value.path).toBe('/elsewhere')
  })
})
