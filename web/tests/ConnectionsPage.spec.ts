import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import type { GitConnectionView, ServiceConnectionView } from '@/features/settings/connectionsApi'
import ConnectionsPage from '@/features/settings/pages/ConnectionsPage.vue'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApiDeferred, type Route, stubApi, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []

// Made-up tokens, shaped like no well-known key. They never appear in a fixture the server could answer with.
const TOKEN = 'ztk-PLAIN-git-task3-9Kx3Wv7Lm2Qp8R'
const NEW_TOKEN = 'ztk-PLAIN-git-task3-4Mn8Bv2Cx6Yz1Q'

const githubHelp =
  'In GitHub, open Settings, then Developer settings, then Personal access tokens, then Fine-grained tokens, ' +
  'and choose Generate new token. Give it only the repositories the agent needs, with Contents and Pull requests (Read and write), ' +
  'Actions and Commit statuses (Read), and Issues (Read and write) if wanted.'
const githubUrl = 'https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens'

const githubCard = (over: Partial<GitConnectionView> = {}): GitConnectionView => ({
  id: null,
  kind: 'github',
  displayName: 'GitHub',
  secretLabel: 'Personal access token',
  secretHelp: githubHelp,
  helpUrl: githubUrl,
  account: null,
  connectedAt: null,
  ...over,
})

/** A second provider proves the page is provider-neutral: everything on the card comes from the server's view. */
const gitlabCard = (over: Partial<GitConnectionView> = {}): GitConnectionView => ({
  id: null,
  kind: 'gitlab',
  displayName: 'GitLab',
  secretLabel: 'Project access token',
  secretHelp: 'In GitLab, make a project access token.',
  helpUrl: 'https://docs.gitlab.com/user/project/settings/project_access_tokens/',
  account: null,
  connectedAt: null,
  ...over,
})

const shell: Record<string, Route> = {
  // The page sits inside the app shell, which loads the room directory, non-Git services, and MCP OAuth connections.
  'GET /api/me/connections': { status: 200, body: [] },
  'GET /api/me/mcp/oauth': { status: 200, body: [] },
  'GET /api/rooms': { status: 200, body: [] },
  'GET /api/people': { status: 200, body: [] },
  'GET /api/agents': { status: 200, body: [] },
}

const haHelp =
  'In Home Assistant, open your profile (bottom left), choose the Security tab, and under Long-lived access tokens choose Create token. Copy it straight away: Home Assistant shows it once.'
const haAddressHelp =
  'The address you open Home Assistant at, such as http://192.168.1.20:8123. Use its IP address: names ending in .local may not work here.'
const haCard = (over: Partial<ServiceConnectionView> = {}): ServiceConnectionView => ({
  id: null,
  kind: 'home_assistant',
  displayName: 'Home Assistant',
  secretLabel: 'Long-lived access token',
  secretHelp: haHelp,
  helpUrl: 'https://www.home-assistant.io/docs/authentication/',
  addressLabel: 'Address',
  addressHelp: haAddressHelp,
  address: null,
  account: null,
  connectedAt: null,
  ...over,
})

async function mountPage(cards: GitConnectionView[], extra: Record<string, Route> = {}) {
  const routes: Record<string, Route> = {
    'GET /api/me/git/connections': { status: 200, body: cards },
    ...shell,
    ...extra,
  }
  const stub = stubApi(routes)
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/settings/connections')
  const client = testQueryClient()
  const wrapper = mount(ConnectionsPage, { global: { plugins: [pinia, router, queryPlugin(client)] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, router, client, routes, ...stub }
}

const cardOf = (wrapper: VueWrapper, kind: string) => wrapper.get(`[data-connection="${kind}"]`)
const submit = (card: ReturnType<typeof cardOf>) => card.get('form').trigger('submit')
const inputOf = (card: ReturnType<typeof cardOf>) => card.get('input')?.element as HTMLInputElement
const callsTo = (calls: string[], method: string, path: string) => calls.filter((c) => c === `${method} ${path}`)

describe('ConnectionsPage', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('shows_skeletons_while_the_list_loads', async () => {
    const deferred = stubApiDeferred({ ...shell }, 'GET /api/me/git/connections')
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/connections')
    const wrapper = mount(ConnectionsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)

    const busy = wrapper.get('[aria-label="Loading your connections"]')
    expect(busy.attributes('aria-busy')).toBe('true')
    expect(wrapper.find('[data-service-loading]').exists()).toBe(true)
    expect(wrapper.find('[data-connection]').exists()).toBe(false)

    deferred.release({ status: 200, body: [githubCard()] })
    for (let i = 0; i < 4; i++) await flush()
    expect(wrapper.find('[aria-busy="true"]').exists()).toBe(false)
    expect(wrapper.find('[data-connection="github"]').exists()).toBe(true)
  })

  it('a_failed_first_load_shows_the_servers_sentence_and_no_cards_or_empty_state', async () => {
    const { wrapper } = await mountPage([], { 'GET /api/me/git/connections': { status: 403, body: { title: 'Forbidden' } } })

    expect(wrapper.get('[data-error]').text()).toBe('Forbidden')
    expect(wrapper.find('[data-empty]').exists()).toBe(false)
    expect(wrapper.find('[data-connection]').exists()).toBe(false)
  })

  it('an_install_with_no_providers_says_so', async () => {
    const { wrapper } = await mountPage([])

    expect(wrapper.get('[data-empty]').text()).toContain('No personal connections are enabled yet')
    expect(wrapper.find('[data-connection]').exists()).toBe(false)
  })

  it('a_card_shows_the_servers_name_label_help_and_link_as_they_came', async () => {
    const { wrapper } = await mountPage([githubCard()])

    const card = cardOf(wrapper, 'github')
    expect(card.text()).toContain('GitHub')
    expect(card.get('label').text()).toBe('Personal access token')
    // The setup help is the server's sentence, verbatim, never the page's own.
    expect(card.text()).toContain(githubHelp)

    const help = card.get('a[data-help]')
    expect(help.attributes('href')).toBe(githubUrl)
    expect(help.attributes('rel')).toContain('noopener')
    expect(help.attributes('target')).toBe('_blank')
  })

  it('warns_that_a_connected_token_reaches_everything_it_can_during_a_command', async () => {
    const { wrapper } = await mountPage([githubCard()])

    const warning = cardOf(wrapper, 'github').get('[data-warning]').text().replace(/\s+/g, ' ')
    expect(warning).toBe(
      'While a command runs, any process or Git hook in the workspace can use this connection for anything the token allows, ' +
        "including another member's process in a shared room. Meshstead does not narrow what the token itself allows. " +
        "A token that can push can also change or merge into main: only your provider's branch rules can stop that.",
    )
  })

  it('says_what_a_connection_is_for', async () => {
    const { wrapper } = await mountPage([githubCard()])

    expect(wrapper.text().replace(/\s+/g, ' ')).toContain(
      'Connect services, MCP servers, and Git providers so your agents can use them on your behalf. ' +
        'Tokens are stored encrypted on this server and never shown again.',
    )
  })

  it('a_connected_card_shows_account_and_time_and_a_way_to_remove_it', async () => {
    const { wrapper } = await mountPage([
      githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' }),
      gitlabCard(),
    ])

    const connected = cardOf(wrapper, 'github')
    expect(connected.get('[data-connected]').text()).toContain('jeffcj')
    expect(connected.get('[data-connected]').text()).toContain('Nov 20, 2030')
    expect(connected.find('button[data-remove]').exists()).toBe(true)

    // The unconnected provider shows neither the connected state nor a Remove.
    const unconnected = cardOf(wrapper, 'gitlab')
    expect(unconnected.find('[data-connected]').exists()).toBe(false)
    expect(unconnected.find('button[data-remove]').exists()).toBe(false)
  })

  it('git_lfs_is_refused_while_a_connection_is_active', async () => {
    const { wrapper } = await mountPage([
      githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' }),
      gitlabCard(),
    ])

    const lfs = cardOf(wrapper, 'github').get('[data-lfs]').text()
    expect(lfs).toContain('Git LFS is refused')
    expect(lfs).toContain('anonymous')
    expect(cardOf(wrapper, 'gitlab').find('[data-lfs]').exists()).toBe(false)
  })

  it('connect_sends_the_token_once_clears_it_and_reads_the_list_again', async () => {
    const { wrapper, calls, fetchMock } = await mountPage([githubCard()], {
      'PUT /api/me/git/connections/github': { status: 200, body: githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' }) },
    })

    const card = cardOf(wrapper, 'github')
    await card.get('input').setValue(TOKEN)
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()

    expect(callsTo(calls, 'PUT', '/api/me/git/connections/github')).toHaveLength(1)
    const put = fetchMock.mock.calls.find((c) => String(c[1]?.method) === 'PUT')!
    expect(JSON.parse(String(put[1]?.body))).toEqual({ secret: TOKEN })
    // A successful save reads the list again, through the connections root.
    expect(callsTo(calls, 'GET', '/api/me/git/connections')).toHaveLength(2)

    // The field is write-only: cleared after the save, and the token is nowhere in the page.
    expect(inputOf(cardOf(wrapper, 'github')).value).toBe('')
    expect(wrapper.html()).not.toContain(TOKEN)
  })

  it('a_blank_token_is_refused_without_asking_the_server', async () => {
    const { wrapper, calls } = await mountPage([githubCard()])

    const card = cardOf(wrapper, 'github')
    await card.get('input').setValue('   ')
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()

    expect(card.get('[data-error]').text()).toBe('Enter a token first.')
    expect(calls.some((c) => c.startsWith('PUT'))).toBe(false)
  })

  it('a_declined_token_shows_the_servers_fixed_sentence_and_stores_nothing', async () => {
    const refused = "GitHub didn't accept that token. Make a new personal access token and try again."
    const { wrapper, calls } = await mountPage([githubCard()], {
      'PUT /api/me/git/connections/github': { status: 400, body: { title: refused } },
    })

    const card = cardOf(wrapper, 'github')
    await card.get('input').setValue(TOKEN)
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()

    // The refusal's own sentence, as it is; a refusal reads nothing again and the token stays for another try.
    expect(card.get('[data-error]').text()).toBe(refused)
    expect(callsTo(calls, 'GET', '/api/me/git/connections')).toHaveLength(1)
    expect(inputOf(card).value).toBe(TOKEN)
  })

  it('replacing_a_connection_sends_the_new_token_and_reads_the_list_again', async () => {
    const { wrapper, calls } = await mountPage([githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' })], {
      'PUT /api/me/git/connections/github': { status: 200, body: githubCard({ id: 'c2', account: 'jeffcj', connectedAt: '2030-11-23T09:00:00Z' }) },
    })

    const card = cardOf(wrapper, 'github')
    // Connected cards collapse credentials behind Update credentials toggle.
    expect(card.find('input').exists()).toBe(false)
    await card.get('[data-update-credentials]').trigger('click')
    expect(card.get('button[type="submit"]').text()).toBe('Replace token')
    await card.get('input').setValue(NEW_TOKEN)
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()

    expect(callsTo(calls, 'PUT', '/api/me/git/connections/github')).toHaveLength(1)
    expect(callsTo(calls, 'GET', '/api/me/git/connections')).toHaveLength(2)
    expect(wrapper.html()).not.toContain(NEW_TOKEN)
  })

  it('remove_deletes_the_connection_and_reads_the_list_again', async () => {
    const routes: Record<string, Route> = {
      'GET /api/me/git/connections': { status: 200, body: [githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' })] },
      ...shell,
      'DELETE /api/me/git/connections/c1': { status: 204 },
    }
    const stub = stubApi(routes)
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/connections')
    const wrapper = mount(ConnectionsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    // The removal lands and the list is read again: this time the server answers with the card unconnected.
    routes['GET /api/me/git/connections'] = { status: 200, body: [githubCard()] }
    await cardOf(wrapper, 'github').get('button[data-remove]').trigger('click')
    await flush()
    expect(stub.calls.filter((c) => c === 'DELETE /api/me/git/connections/c1')).toHaveLength(0)
    ;(document.body.querySelector('[data-testid="confirm-remove-git-connection"]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()
    expect(stub.calls.filter((c) => c === 'DELETE /api/me/git/connections/c1')).toHaveLength(1)
    expect(stub.calls.filter((c) => c === 'GET /api/me/git/connections')).toHaveLength(2)
    expect(cardOf(wrapper, 'github').find('button[data-remove]').exists()).toBe(false)
  })

  // A removal that lands while a replacement is still being checked would be undone by it, and the other way round.
  async function mountHolding(deferredKey: string, card: GitConnectionView, extra: Record<string, Route> = {}) {
    const stub = stubApiDeferred({ 'GET /api/me/git/connections': { status: 200, body: [card] }, ...shell, ...extra }, deferredKey)
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/connections')
    const wrapper = mount(ConnectionsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()
    return { wrapper, ...stub }
  }
  const connected = () => githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' })
  const disabled = (wrapper: VueWrapper, selector: string) => cardOf(wrapper, 'github').get(selector).attributes('disabled') !== undefined

  it('a_connection_cannot_be_removed_while_its_replacement_is_being_checked', async () => {
    const { wrapper, calls, release } = await mountHolding('PUT /api/me/git/connections/github', connected(), {
      'DELETE /api/me/git/connections/c1': { status: 204 },
    })
    expect(disabled(wrapper, 'button[data-remove]')).toBe(false)
    await cardOf(wrapper, 'github').get('[data-update-credentials]').trigger('click')
    await cardOf(wrapper, 'github').get('input').setValue(NEW_TOKEN)
    await submit(cardOf(wrapper, 'github'))
    await flush()

    expect(disabled(wrapper, 'button[data-remove]')).toBe(true)
    await cardOf(wrapper, 'github').get('button[data-remove]').trigger('click')
    expect(callsTo(calls, 'DELETE', '/api/me/git/connections/c1')).toHaveLength(0)

    release({ status: 200, body: connected() })
    for (let i = 0; i < 6; i++) await flush()
    expect(disabled(wrapper, 'button[data-remove]')).toBe(false)
  })

  it('a_token_cannot_be_replaced_while_its_connection_is_being_removed', async () => {
    const { wrapper, calls, release } = await mountHolding('DELETE /api/me/git/connections/c1', connected(), {
      'PUT /api/me/git/connections/github': { status: 200, body: connected() },
    })
    await cardOf(wrapper, 'github').get('[data-update-credentials]').trigger('click')
    await cardOf(wrapper, 'github').get('input').setValue(NEW_TOKEN)
    await cardOf(wrapper, 'github').get('button[data-remove]').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-remove-git-connection"]') as HTMLButtonElement).click()
    await flush()

    expect(disabled(wrapper, 'button[type="submit"]')).toBe(true)
    await submit(cardOf(wrapper, 'github'))
    expect(callsTo(calls, 'PUT', '/api/me/git/connections/github')).toHaveLength(0)

    release({ status: 204 })
    for (let i = 0; i < 6; i++) await flush()
    expect(disabled(wrapper, 'button[type="submit"]')).toBe(false)
  })

  it('a_replaced_connection_cannot_be_removed_until_the_list_is_read_again', async () => {
    const { wrapper, fetchMock, release } = await mountHolding('never', connected())
    void release
    const answer = fetchMock.getMockImplementation()!
    let finish!: (r: Response) => void
    const held = new Promise<Response>((r) => { finish = r })
    const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
    const fresh = githubCard({ id: 'c2', account: 'jeffcj', connectedAt: '2030-11-23T09:00:00Z' })
    fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      if (init?.method === 'PUT') return json(fresh)
      if (url.pathname === '/api/me/git/connections') return held
      return answer(input, init)
    })
    await cardOf(wrapper, 'github').get('[data-update-credentials]').trigger('click')
    await cardOf(wrapper, 'github').get('input').setValue(NEW_TOKEN)
    await submit(cardOf(wrapper, 'github'))
    for (let i = 0; i < 4; i++) await flush()
    expect(disabled(wrapper, 'button[data-remove]')).toBe(true)

    finish(json([fresh]))
    for (let i = 0; i < 6; i++) await flush()
    expect(disabled(wrapper, 'button[data-remove]')).toBe(false)
  })

  it('a_failed_refetch_keeps_the_stale_cards_and_says_why', async () => {
    const { wrapper, routes } = await mountPage([githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' })], {
      'DELETE /api/me/git/connections/c1': { status: 204 },
    })

    // The server goes wrong after the first read: a refetch (here, the removal's) now fails.
    routes['GET /api/me/git/connections'] = { status: 500, body: { title: 'The connections could not be read again.' } }
    await cardOf(wrapper, 'github').get('button[data-remove]').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-remove-git-connection"]') as HTMLButtonElement).click()
    for (let i = 0; i < 6; i++) await flush()

    // The stale card stays, and the error line above it says why.
    expect(cardOf(wrapper, 'github').get('[data-connected]').text()).toContain('jeffcj')
    expect(wrapper.get('[data-error]').text()).toBe('The connections could not be read again.')
  })

  it('the_token_never_lands_in_query_state', async () => {
    const { wrapper, client } = await mountPage([githubCard()], {
      'PUT /api/me/git/connections/github': { status: 200, body: githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' }) },
    })

    const card = cardOf(wrapper, 'github')
    await card.get('input').setValue(TOKEN)
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()

    // The query cache holds only what the server answered with; the typed token is not part of it.
    expect(JSON.stringify(client.getQueryData(keys.connections.mine()))).not.toContain(TOKEN)
    expect(wrapper.html()).not.toContain(TOKEN)
  })

  it('the_token_is_not_retained_in_any_query_or_mutation_state_after_a_save', async () => {
    const { wrapper, client } = await mountPage([githubCard()], {
      'PUT /api/me/git/connections/github': { status: 200, body: githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' }) },
    })

    const card = cardOf(wrapper, 'github')
    await card.get('input').setValue(TOKEN)
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()

    // Clearing the field is not clearing TanStack's caches: scan every query's data and every mutation's variables and data.
    // A mutation keeps its variables after success, so a secret that rode in as variables would still be readable here.
    const cached = [
      ...client.getQueryCache().getAll().map((q) => JSON.stringify(q.state.data)),
      ...client.getMutationCache().getAll().map((m) => JSON.stringify(m.state.variables)),
      ...client.getMutationCache().getAll().map((m) => JSON.stringify(m.state.data)),
    ].join('\n')
    expect(cached).not.toContain(TOKEN)
    expect(inputOf(cardOf(wrapper, 'github')).value).toBe('')
    expect(wrapper.html()).not.toContain(TOKEN)
  })

  it('the_token_field_is_a_password_input_autocomplete_never_remembers', async () => {
    const { wrapper } = await mountPage([githubCard(), gitlabCard()])

    for (const kind of ['github', 'gitlab']) {
      const input = cardOf(wrapper, kind).get('input')
      expect(input.attributes('type')).toBe('password')
      expect(input.attributes('autocomplete')).toBe('off')
    }
  })

  it('controls_stay_usable_on_a_phone', async () => {
    const { wrapper } = await mountPage([githubCard({ id: 'c1', account: 'jeffcj', connectedAt: '2030-11-20T08:00:00Z' })])

    const card = cardOf(wrapper, 'github')
    await card.get('[data-update-credentials]').trigger('click')
    for (const button of [card.get('[data-update-credentials]'), card.get('button[type="submit"]'), card.get('button[data-remove]')]) {
      expect(button.classes()).toContain('pointer-coarse:min-h-11')
    }
  })

  it('one_card_per_provider_and_a_failure_on_one_leaves_the_other_alone', async () => {
    const refused = "GitHub didn't accept that token. Make a new personal access token and try again."
    const { wrapper } = await mountPage([githubCard(), gitlabCard()], {
      'PUT /api/me/git/connections/github': { status: 400, body: { title: refused } },
    })

    const github = cardOf(wrapper, 'github')
    await github.get('input').setValue(TOKEN)
    await submit(github)
    for (let i = 0; i < 4; i++) await flush()

    // The declined sentence sits on the declined provider's card only.
    expect(github.get('[data-error]').text()).toBe(refused)
    expect(cardOf(wrapper, 'gitlab').find('[data-error]').exists()).toBe(false)
  })
})

describe('Service connections', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  async function mountWithServices(services: ServiceConnectionView[], extra: Record<string, Route> = {}) {
    return mountPage([githubCard()], {
      'GET /api/me/connections': { status: 200, body: services },
      ...extra,
    })
  }

  it('renders_address_token_help_and_scope_note_without_git_warnings', async () => {
    const { wrapper } = await mountWithServices([haCard()])

    const card = cardOf(wrapper, 'home_assistant')
    expect(card.text()).toContain('Home Assistant')
    expect(card.text()).toContain(haHelp)
    expect(card.text()).toContain(haAddressHelp)
    expect(card.get('label[for="address-home_assistant"]').text()).toBe('Address')
    expect(card.get('label[for="token-home_assistant"]').text()).toBe('Long-lived access token')

    const tokenInput = card.get('#token-home_assistant')
    expect(tokenInput.attributes('type')).toBe('password')
    expect(tokenInput.attributes('autocomplete')).toBe('off')

    expect(card.get('[data-scope-note]').text()).toContain('Agents can only use this connection in your private chat')
    expect(card.find('[data-warning]').exists()).toBe(false)
    expect(card.find('[data-lfs]').exists()).toBe(false)
    expect(card.get('a[data-help]').attributes('href')).toBe('https://www.home-assistant.io/docs/authentication/')
  })

  it('refuses_blank_address_or_token_without_calling_server', async () => {
    const { wrapper, calls } = await mountWithServices([haCard()])

    const card = cardOf(wrapper, 'home_assistant')
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()
    expect(card.get('[data-error]').text()).toBe('Enter an address first.')
    expect(calls.some((c) => c.startsWith('PUT'))).toBe(false)

    await card.get('#address-home_assistant').setValue('http://10.0.0.20:8123')
    await card.get('#token-home_assistant').setValue('   ')
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()
    expect(card.get('[data-error]').text()).toBe('Enter a token first.')
    expect(calls.some((c) => c.startsWith('PUT'))).toBe(false)
  })

  it('connects_service_clears_token_keeps_token_out_of_caches_and_refetches', async () => {
    const connected = haCard({
      id: 'ha-1',
      address: 'http://10.0.0.20:8123',
      account: 'Homelab',
      connectedAt: '2030-11-20T08:00:00Z',
    })
    const { wrapper, calls, fetchMock, client } = await mountWithServices([haCard()], {
      'PUT /api/me/connections/home_assistant': { status: 200, body: connected },
    })

    const card = cardOf(wrapper, 'home_assistant')
    await card.get('#address-home_assistant').setValue('http://10.0.0.20:8123')
    await card.get('#token-home_assistant').setValue(TOKEN)
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()

    expect(callsTo(calls, 'PUT', '/api/me/connections/home_assistant')).toHaveLength(1)
    const put = fetchMock.mock.calls.find((c) => String(c[1]?.method) === 'PUT')!
    expect(JSON.parse(String(put[1]?.body))).toEqual({ secret: TOKEN, address: 'http://10.0.0.20:8123' })
    expect(callsTo(calls, 'GET', '/api/me/connections')).toHaveLength(2)

    const tokenEl = cardOf(wrapper, 'home_assistant').get('#token-home_assistant').element as HTMLInputElement
    expect(tokenEl.value).toBe('')
    expect(wrapper.html()).not.toContain(TOKEN)

    const cached = [
      ...client.getQueryCache().getAll().map((q) => JSON.stringify(q.state.data)),
      ...client.getMutationCache().getAll().map((m) => JSON.stringify(m.state.variables)),
      ...client.getMutationCache().getAll().map((m) => JSON.stringify(m.state.data)),
    ].join('\n')
    expect(cached).not.toContain(TOKEN)
  })

  it('connected_card_displays_account_address_update_and_remove_controls', async () => {
    const { wrapper } = await mountWithServices([
      haCard({
        id: 'ha-1',
        address: 'http://10.0.0.20:8123',
        account: 'Homelab',
        connectedAt: '2030-11-20T08:00:00Z',
      }),
    ])

    const card = cardOf(wrapper, 'home_assistant')
    expect(card.get('[data-connected]').text()).toContain('Homelab')
    expect(card.get('[data-connected]').text()).toContain('Nov 20, 2030')
    expect(card.get('[data-address]').text()).toBe('http://10.0.0.20:8123')
    expect(card.find('#token-home_assistant').exists()).toBe(false)
    expect(card.find('button[data-remove]').exists()).toBe(true)

    await card.get('[data-update-credentials]').trigger('click')
    expect((card.get('#address-home_assistant').element as HTMLInputElement).value).toBe('http://10.0.0.20:8123')
    expect(card.get('button[type="submit"]').text()).toBe('Update')
  })

  it('declined_save_shows_server_message_and_keeps_inputs_for_retry', async () => {
    const refused = 'Only an admin can allow a new address on the local network. Ask an admin to connect it first, then try again.'
    const { wrapper } = await mountWithServices([haCard()], {
      'PUT /api/me/connections/home_assistant': { status: 403, body: { title: refused } },
    })

    const card = cardOf(wrapper, 'home_assistant')
    await card.get('#address-home_assistant').setValue('http://10.0.0.25:8123')
    await card.get('#token-home_assistant').setValue(TOKEN)
    await submit(card)
    for (let i = 0; i < 4; i++) await flush()

    expect(card.get('[data-error]').text()).toBe(refused)
    expect((card.get('#address-home_assistant').element as HTMLInputElement).value).toBe('http://10.0.0.25:8123')
    expect((card.get('#token-home_assistant').element as HTMLInputElement).value).toBe(TOKEN)
  })

  it('remove_deletes_service_connection_and_blocks_concurrent_update', async () => {
    const connected = haCard({
      id: 'ha-1',
      address: 'http://10.0.0.20:8123',
      account: 'Homelab',
      connectedAt: '2030-11-20T08:00:00Z',
    })
    const stub = stubApiDeferred(
      {
        ...shell,
        'GET /api/me/git/connections': { status: 200, body: [githubCard()] },
        'GET /api/me/connections': { status: 200, body: [connected] },
        'PUT /api/me/connections/home_assistant': { status: 200, body: connected },
      },
      'DELETE /api/me/connections/ha-1',
    )
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/connections')
    const wrapper = mount(ConnectionsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    const card = cardOf(wrapper, 'home_assistant')
    await card.get('[data-update-credentials]').trigger('click')
    await card.get('#token-home_assistant').setValue(NEW_TOKEN)
    await card.get('button[data-remove]').trigger('click')
    await flush()
    ;(document.body.querySelector('[data-testid="confirm-remove-service-connection"]') as HTMLButtonElement).click()
    await flush()

    expect(card.get('button[type="submit"]').attributes('disabled')).toBeDefined()
    await submit(card)
    expect(callsTo(stub.calls, 'PUT', '/api/me/connections/home_assistant')).toHaveLength(0)

    stub.release({ status: 204 })
    for (let i = 0; i < 6; i++) await flush()
    expect(callsTo(stub.calls, 'DELETE', '/api/me/connections/ha-1')).toHaveLength(1)
    expect(callsTo(stub.calls, 'GET', '/api/me/connections')).toHaveLength(2)
    expect(cardOf(wrapper, 'home_assistant').get('button[type="submit"]').attributes('disabled')).toBeUndefined()
  })

  it('cannot_remove_service_connection_while_update_is_pending', async () => {
    const connected = haCard({
      id: 'ha-1',
      address: 'http://10.0.0.20:8123',
      account: 'Homelab',
      connectedAt: '2030-11-20T08:00:00Z',
    })
    const stub = stubApiDeferred(
      {
        ...shell,
        'GET /api/me/git/connections': { status: 200, body: [githubCard()] },
        'GET /api/me/connections': { status: 200, body: [connected] },
        'DELETE /api/me/connections/ha-1': { status: 204 },
      },
      'PUT /api/me/connections/home_assistant',
    )
    const pinia = createPinia()
    setActivePinia(pinia)
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/settings/connections')
    const wrapper = mount(ConnectionsPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    const card = cardOf(wrapper, 'home_assistant')
    await card.get('[data-update-credentials]').trigger('click')
    await card.get('#token-home_assistant').setValue(NEW_TOKEN)
    await submit(card)
    await flush()

    expect(card.get('button[data-remove]').attributes('disabled')).toBeDefined()
    await card.get('button[data-remove]').trigger('click')
    expect(callsTo(stub.calls, 'DELETE', '/api/me/connections/ha-1')).toHaveLength(0)

    stub.release({ status: 200, body: connected })
    for (let i = 0; i < 6; i++) await flush()
    expect(cardOf(wrapper, 'home_assistant').get('button[data-remove]').attributes('disabled')).toBeUndefined()
  })

  it('shows_reconnect_required_badge_error_and_reconnect_action_for_git_and_service_connections', async () => {
    const assignSpy = vi.fn()
    Object.defineProperty(window, 'location', {
      value: { ...window.location, assign: assignSpy },
      writable: true,
      configurable: true,
    })

    const { wrapper, calls } = await mountPage(
      [
        githubCard({
          id: 'gh-1',
          account: 'jeffcj',
          connectedAt: '2030-11-20T08:00:00Z',
          reconnectRequired: true,
          lastRefreshError: 'Refresh token was revoked.',
          accessTokenExpiresAt: '2030-11-20T09:00:00Z',
          oauth: { available: true, scopeOptions: [{ id: 'repo', label: 'Repos' }] },
        }),
      ],
      {
        'GET /api/me/connections': {
          status: 200,
          body: [
            haCard({
              id: 'ha-1',
              address: 'http://10.0.0.20:8123',
              account: 'Homelab',
              connectedAt: '2030-11-20T08:00:00Z',
              reconnectRequired: true,
              lastRefreshError: 'Token expired and refresh failed.',
              accessTokenExpiresAt: '2030-11-20T10:00:00Z',
            }),
          ],
        },
        'POST /api/oauth/connections/github/start': {
          status: 200,
          body: { authorizeUrl: 'https://github.com/login/oauth/authorize?state=xyz' },
        },
      },
    )

    const gh = cardOf(wrapper, 'github')
    const ghBadge = gh.get('[data-reconnect-required]')
    expect(ghBadge.text()).toBe('Reconnect required')
    expect(ghBadge.classes()).toEqual(
      expect.arrayContaining(['bg-status-warning/15', 'text-status-warning', 'border-status-warning/40']),
    )
    expect(gh.get('[data-refresh-error]').text()).toBe('Refresh token was revoked.')
    expect(gh.get('[data-connected]').text()).toContain('Token expires')
    const ghReconnect = gh.get('[data-reconnect-action]')
    expect(ghReconnect.classes()).toContain('pointer-coarse:min-h-11')
    await ghReconnect.trigger('click')
    await flush()
    expect(calls).toContain('POST /api/oauth/connections/github/start')
    expect(assignSpy).toHaveBeenCalledWith('https://github.com/login/oauth/authorize?state=xyz')

    const ha = cardOf(wrapper, 'home_assistant')
    const haBadge = ha.get('[data-reconnect-required]')
    expect(haBadge.text()).toBe('Reconnect required')
    expect(haBadge.classes()).toEqual(
      expect.arrayContaining(['bg-status-warning/15', 'text-status-warning', 'border-status-warning/40']),
    )
    expect(ha.get('[data-refresh-error]').text()).toBe('Token expired and refresh failed.')
    expect(ha.get('[data-connected]').text()).toContain('Token expires')
    const haReconnect = ha.get('[data-reconnect-action]')
    expect(haReconnect.classes()).toContain('pointer-coarse:min-h-11')
    expect(ha.find('#token-home_assistant').exists()).toBe(false)
    await haReconnect.trigger('click')
    expect(ha.find('#token-home_assistant').exists()).toBe(true)
  })

  it('shows_connected_apps_link_and_revocation_aware_remove_dialog_for_oauth_vs_pat_github', async () => {
    const { wrapper } = await mountPage([
      githubCard({
        id: 'gh-oauth',
        account: 'jeffcj',
        connectedAt: '2030-11-20T08:00:00Z',
        connectedViaOAuth: true,
        supportsUpstreamRevocation: true,
        connectedAppsUrl: 'https://github.com/settings/applications',
        oauth: {
          available: true,
          scopeOptions: [{ id: 'repo', label: 'Repos' }],
          supportsUpstreamRevocation: true,
          connectedAppsUrl: 'https://github.com/settings/applications',
        },
      }),
      gitlabCard({
        id: 'gl-pat',
        account: 'jeffgl',
        connectedAt: '2030-11-20T08:00:00Z',
        connectedViaOAuth: false,
        supportsUpstreamRevocation: false,
        connectedAppsUrl: null,
        oauth: {
          available: true,
          scopeOptions: [{ id: 'api', label: 'API' }],
          supportsUpstreamRevocation: true,
          connectedAppsUrl: 'https://gitlab.example/oauth/applications',
        },
      }),
    ])

    const gh = cardOf(wrapper, 'github')
    const appsLink = gh.get('a[data-connected-apps-link]')
    expect(appsLink.attributes('href')).toBe('https://github.com/settings/applications')
    expect(appsLink.attributes('target')).toBe('_blank')
    expect(appsLink.attributes('rel')).toContain('noopener')
    expect(appsLink.text()).toContain('Manage app access')

    await gh.get('button[data-remove]').trigger('click')
    await flush()
    expect(document.body.textContent).toContain('Meshstead will revoke this OAuth grant')
    const cancelBtn = Array.from(document.body.querySelectorAll('button')).find((b) => b.textContent?.includes('Cancel'))
    cancelBtn?.click()
    await flush()

    const gl = cardOf(wrapper, 'gitlab')
    expect(gl.find('a[data-connected-apps-link]').exists()).toBe(false)
    await gl.get('button[data-remove]').trigger('click')
    await flush()
    expect(document.body.textContent).toContain("revoke it in your provider's settings")
  })
})
