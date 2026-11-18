import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import SearchCard from '@/features/admin/components/SearchCard.vue'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

// The sentences are the plan's Copy table, written out here so a change to the card's words fails a spec.
const NOTICE_BRAVE =
  "The words of each search are sent to the service chosen here. An agent chooses those words from the conversation. Nothing else is sent with them. That service's terms apply."
const NOTICE_SEARXNG =
  'The words of each search are sent to the server named here, which passes them on to the search engines it is set to use. An agent chooses those words from the conversation. Nothing else is sent with them.'
const NO_KEY = 'Brave needs an API key.'
const SHORT_KEY = 'A key is at least 8 characters.'
const KEY_CHARACTERS = 'A key holds only letters, digits and symbols, with no spaces.'
const BAD_ADDRESS = "A SearXNG server's address is a full http or https address, with no name, password, query or fragment in it."

// Not a real key: a made-up string, long enough to pass the server's length rule.
const TYPED_KEY = 'test-only-key-0123456789'

const off = { kind: 'off', url: null, keySet: false, keyLast4: null }
const brave = { kind: 'brave', url: null, keySet: true, keyLast4: '7890' }
const searxng = { kind: 'searxng', url: 'http://searxng:8080', keySet: false, keyLast4: null }

const GET = 'GET /api/admin/search'
const PUT = 'PUT /api/admin/search'

async function settle() {
  for (let i = 0; i < 4; i++) await flush()
}

async function mountCard(view: unknown, routes: Parameters<typeof stubApi>[0] = {}) {
  const stub = stubApi({ [GET]: { status: 200, body: view }, [PUT]: { status: 204 }, ...routes })
  const client = testQueryClient()
  const wrapper = mount(SearchCard, { global: { plugins: [queryPlugin(client)] }, attachTo: document.body })
  await settle()
  return { wrapper, client, ...stub }
}

/** Everything TanStack Query holds: every query's key and state, and every mutation's key, variables and state. */
const held = (client: ReturnType<typeof testQueryClient>) =>
  JSON.stringify({
    queries: client.getQueryCache().getAll().map((q) => ({ key: q.queryKey, state: q.state })),
    mutations: client.getMutationCache().getAll().map((m) => ({ key: m.options.mutationKey, state: m.state })),
  })

/** The body of the PUT the card sent last. */
const putBody = (fetchMock: ReturnType<typeof stubApi>['fetchMock']) => {
  const puts = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
  return JSON.parse(puts.at(-1)![1]!.body as string)
}
const putCount = (fetchMock: ReturnType<typeof stubApi>['fetchMock']) => fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').length

/** Opens the service select and picks an option the way a person does (the options are in a portal on the document). */
async function choose(wrapper: ReturnType<typeof mount>, label: string) {
  const trigger = wrapper.get('#search-kind').element
  trigger.dispatchEvent(pointerEvent('pointerdown'))
  await settle()
  const option = [...document.querySelectorAll<HTMLElement>('[role="option"]')].find((o) => o.textContent?.trim() === label)
  if (!option) throw new Error(`no option "${label}"`)
  // The open menu ignores a pointerup within 10px of the press that opened it, so the pointer moves away first.
  document.dispatchEvent(pointerEvent('pointermove', 50))
  option.dispatchEvent(pointerEvent('pointerdown', 50))
  option.dispatchEvent(pointerEvent('pointerup', 50))
  await settle()
}

/** jsdom has no PointerEvent in every version; a mouse event with the pointer's type is what the select reads. */
function pointerEvent(type: string, at = 0): Event {
  const e = new MouseEvent(type, { bubbles: true, cancelable: true, button: 0, clientX: at, clientY: at })
  Object.defineProperty(e, 'pointerType', { value: 'mouse' })
  return e
}

const button = (wrapper: ReturnType<typeof mount>, label: string) => wrapper.findAll('button').find((b) => b.text() === label)
const save = (wrapper: ReturnType<typeof mount>) => button(wrapper, 'Save')!
const keyInput = (wrapper: ReturnType<typeof mount>) => wrapper.get('input#search-key').element as HTMLInputElement
const alerts = (wrapper: ReturnType<typeof mount>) => wrapper.findAll('[role="alert"]').map((a) => a.text())

describe('SearchCard', () => {
  beforeEach(() => {
    // jsdom has no pointer capture or scrolling into view, which the select's open menu calls.
    Element.prototype.hasPointerCapture ??= () => false
    Element.prototype.releasePointerCapture ??= () => {}
    Element.prototype.scrollIntoView ??= () => {}
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })
  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('titles_itself_and_says_it_is_off_until_a_service_is_chosen', async () => {
    const { wrapper } = await mountCard(off)

    expect(wrapper.text()).toContain('Web search')
    expect(wrapper.text()).toContain('Lets agents search the web with web_search. Off until a service is chosen here.')
  })

  it('off_shows_no_field_no_notice_and_no_turn_off', async () => {
    const { wrapper } = await mountCard(off)

    expect(wrapper.find('input#search-key').exists()).toBe(false)
    expect(wrapper.find('input#search-url').exists()).toBe(false)
    expect(wrapper.find('[data-notice]').exists()).toBe(false)
    expect(button(wrapper, 'Turn off')).toBeUndefined()
    expect(wrapper.get('#search-kind').text()).toBe('Off')
    expect(wrapper.get('label[for="search-kind"]').text()).toBe('Service')
  })

  it('shows_the_key_field_for_brave_and_the_address_field_for_searxng', async () => {
    const { wrapper } = await mountCard(off)

    await choose(wrapper, 'Brave Search API')
    expect(wrapper.find('input#search-key').exists()).toBe(true)
    expect(wrapper.find('input#search-url').exists()).toBe(false)
    expect(wrapper.get('label[for="search-key"]').text()).toBe('API key')
    expect(wrapper.text()).toContain('From the Brave Search API dashboard.')

    await choose(wrapper, 'SearXNG (a server of your own)')
    expect(wrapper.find('input#search-url').exists()).toBe(true)
    expect(wrapper.find('input#search-key').exists()).toBe(false)
    expect(wrapper.get('label[for="search-url"]').text()).toBe('Server address')
    expect(wrapper.text()).toContain('The address of a SearXNG server, such as http://searxng:8080. Its settings must allow the json format.')
  })

  it('brave_with_a_saved_key_shows_only_its_last_four', async () => {
    const { wrapper } = await mountCard(brave)

    expect(wrapper.get('#search-kind').text()).toBe('Brave Search API')
    expect(keyInput(wrapper).type).toBe('password')
    expect(keyInput(wrapper).placeholder).toBe('•••• 7890')
    expect(wrapper.text()).toContain('Leave empty to keep the current key.')
    expect(button(wrapper, 'Turn off')).toBeDefined()
  })

  it('a_saved_key_with_no_last_four_shows_a_plain_mask', async () => {
    const { wrapper } = await mountCard({ ...brave, keyLast4: null })

    expect(keyInput(wrapper).placeholder).toBe('••••')
  })

  it('searxng_with_an_address_fills_the_address_and_asks_for_no_key', async () => {
    const { wrapper } = await mountCard(searxng)

    expect(wrapper.get('#search-kind').text()).toBe('SearXNG (a server of your own)')
    expect((wrapper.get('input#search-url').element as HTMLInputElement).value).toBe('http://searxng:8080')
    expect(wrapper.find('input#search-key').exists()).toBe(false)
    expect(button(wrapper, 'Turn off')).toBeDefined()
  })

  it('never_puts_the_key_in_the_field', async () => {
    const { wrapper, client } = await mountCard(brave)

    expect(keyInput(wrapper).value).toBe('')
    expect(wrapper.html()).not.toContain('value="')
    // Even after a person types one and saves, the field comes back empty and the page holds no part of it.
    await wrapper.get('input#search-key').setValue(TYPED_KEY)
    expect(keyInput(wrapper).value).toBe(TYPED_KEY)
    await wrapper.get('form').trigger('submit')
    await settle()
    expect(keyInput(wrapper).value).toBe('')
    expect(wrapper.text()).not.toContain(TYPED_KEY)
    expect(wrapper.html()).not.toContain(TYPED_KEY)
    expect(document.body.innerHTML).not.toContain(TYPED_KEY)
    // Nor does TanStack Query: the save is in its mutation cache, and no query key, mutation key, variables or state holds the key.
    expect(client.getMutationCache().getAll()).toHaveLength(1)
    expect(held(client)).not.toContain(TYPED_KEY)
  })

  it('never_echoes_a_key_it_was_sent_into_its_refusal', async () => {
    const { wrapper } = await mountCard(brave, { [PUT]: { status: 400, body: { title: SHORT_KEY } } })

    await wrapper.get('input#search-key').setValue('short')
    await wrapper.get('form').trigger('submit')
    await settle()

    expect(alerts(wrapper)).toEqual([SHORT_KEY])
    expect(wrapper.text()).not.toContain('short')
  })

  it('the_notice_for_the_chosen_service_is_always_shown', async () => {
    const { wrapper } = await mountCard(brave)

    expect(wrapper.get('[data-notice]').text()).toBe(NOTICE_BRAVE)
    expect(wrapper.text()).not.toContain('passes them on to the search engines')

    await choose(wrapper, 'SearXNG (a server of your own)')
    expect(wrapper.get('[data-notice]').text()).toBe(NOTICE_SEARXNG)
    expect(wrapper.text()).not.toContain('That service')

    await choose(wrapper, 'Brave Search API')
    expect(wrapper.get('[data-notice]').text()).toBe(NOTICE_BRAVE)
  })

  it('the_notice_comes_before_the_save_button', async () => {
    const { wrapper } = await mountCard(searxng)

    const notice = wrapper.get('[data-notice]').element
    expect(notice.compareDocumentPosition(save(wrapper).element) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })

  it('saving_brave_sends_the_key_and_says_so', async () => {
    const { wrapper, fetchMock } = await mountCard(off)

    await choose(wrapper, 'Brave Search API')
    await wrapper.get('input#search-key').setValue(TYPED_KEY)
    await wrapper.get('form').trigger('submit')
    await settle()

    expect(putBody(fetchMock)).toEqual({ kind: 'brave', url: null, apiKey: TYPED_KEY })
    expect(toast.success).toHaveBeenCalledWith('Web search saved.')
  })

  it('an_empty_key_is_sent_as_null_so_the_stored_one_is_kept', async () => {
    const { wrapper, fetchMock } = await mountCard(brave)

    await wrapper.get('form').trigger('submit')
    await settle()

    expect(putBody(fetchMock)).toEqual({ kind: 'brave', url: null, apiKey: null })
  })

  it('saving_searxng_sends_the_address_and_no_key', async () => {
    const { wrapper, fetchMock } = await mountCard(off)

    await choose(wrapper, 'SearXNG (a server of your own)')
    await wrapper.get('input#search-url').setValue('http://searxng:8080')
    await wrapper.get('form').trigger('submit')
    await settle()

    expect(putBody(fetchMock)).toEqual({ kind: 'searxng', url: 'http://searxng:8080', apiKey: null })
    expect(toast.success).toHaveBeenCalledWith('Web search saved.')
  })

  it('a_key_typed_for_brave_is_not_sent_once_searxng_is_chosen', async () => {
    const { wrapper, fetchMock } = await mountCard(off)

    await choose(wrapper, 'Brave Search API')
    await wrapper.get('input#search-key').setValue(TYPED_KEY)
    await choose(wrapper, 'SearXNG (a server of your own)')
    await wrapper.get('input#search-url').setValue('http://searxng:8080')
    await wrapper.get('form').trigger('submit')
    await settle()

    expect(putBody(fetchMock).apiKey).toBeNull()
    expect(JSON.stringify(putBody(fetchMock))).not.toContain(TYPED_KEY)
  })

  it('saving_disables_the_buttons_until_the_request_settles', async () => {
    const { release, fetchMock } = stubApiDeferred(
      { [GET]: { status: 200, body: brave } },
      PUT,
    )
    const wrapper = mount(SearchCard, { global: { plugins: [queryPlugin(testQueryClient())] }, attachTo: document.body })
    await settle()

    expect(save(wrapper).attributes('disabled')).toBeUndefined()
    await wrapper.get('form').trigger('submit')
    await flush()
    expect(save(wrapper).attributes('disabled')).toBeDefined()
    expect(button(wrapper, 'Turn off')!.attributes('disabled')).toBeDefined()
    expect(toast.success).not.toHaveBeenCalled()
    // A second submit while it is pending sends nothing more.
    await wrapper.get('form').trigger('submit')
    expect(putCount(fetchMock)).toBe(1)

    release({ status: 204 })
    await settle()
    expect(save(wrapper).attributes('disabled')).toBeUndefined()
    expect(toast.success).toHaveBeenCalledTimes(1)
  })

  it.each([
    ['no key', 'brave', NO_KEY, 'search-key'],
    ['a short key', 'brave', SHORT_KEY, 'search-key'],
    ['a key with a space', 'brave', KEY_CHARACTERS, 'search-key'],
    ['a bad address', 'searxng', BAD_ADDRESS, 'search-url'],
  ])('a_400_shows_its_sentence_for_%s', async (_name, kind, sentence, fieldId) => {
    const { wrapper } = await mountCard(off, { [PUT]: { status: 400, body: { title: sentence } } })
    await choose(wrapper, kind === 'brave' ? 'Brave Search API' : 'SearXNG (a server of your own)')
    await wrapper.get(kind === 'brave' ? 'input#search-key' : 'input#search-url').setValue(kind === 'brave' ? 'x y' : 'ftp://nope')
    await wrapper.get('form').trigger('submit')
    await settle()

    // The sentence is the server's, shown once, under the field it is about, and nothing says it was saved.
    expect(alerts(wrapper)).toEqual([sentence])
    const field = wrapper.get(`input#${fieldId}`)
    expect(field.attributes('aria-invalid')).toBe('true')
    expect(field.element.closest('[data-slot="field"]')!.textContent).toContain(sentence)
    expect(toast.success).not.toHaveBeenCalled()
  })

  it('a_refusal_clears_when_the_field_is_edited', async () => {
    const { wrapper } = await mountCard(searxng, { [PUT]: { status: 400, body: { title: BAD_ADDRESS } } })

    await wrapper.get('form').trigger('submit')
    await settle()
    expect(alerts(wrapper)).toEqual([BAD_ADDRESS])

    await wrapper.get('input#search-url').setValue('http://searxng:8081')
    expect(alerts(wrapper)).toEqual([])
  })

  it('a_failure_that_is_not_a_refusal_is_a_toast_and_the_form_stays', async () => {
    const { wrapper } = await mountCard(brave, { [PUT]: { status: 500, body: { title: 'Something broke.' } } })

    await wrapper.get('input#search-key').setValue(TYPED_KEY)
    await wrapper.get('form').trigger('submit')
    await settle()

    expect(toast.error).toHaveBeenCalledWith('Something broke.')
    expect(toast.success).not.toHaveBeenCalled()
    expect(alerts(wrapper)).toEqual([])
  })

  it('off_saves_off', async () => {
    const { wrapper, fetchMock } = await mountCard(brave)

    await choose(wrapper, 'Off')
    await wrapper.get('form').trigger('submit')
    await settle()

    expect(putBody(fetchMock)).toEqual({ kind: 'off', url: null, apiKey: null })
    expect(toast.success).toHaveBeenCalledWith('Web search turned off.')
  })

  it('turn_off_removes_the_setting_and_then_the_card_reads_off', async () => {
    const stub = stubApi({ [GET]: { status: 200, body: brave }, [PUT]: { status: 204 } })
    const wrapper = mount(SearchCard, { global: { plugins: [queryPlugin(testQueryClient())] }, attachTo: document.body })
    await settle()
    // The next read says search is off.
    stub.fetchMock.mockImplementation(async (_input: RequestInfo | URL, init?: RequestInit) => {
      const method = (init?.method ?? 'GET').toUpperCase()
      return new Response(method === 'PUT' ? null : JSON.stringify(off), { status: method === 'PUT' ? 204 : 200, headers: { 'Content-Type': 'application/json' } })
    })

    await button(wrapper, 'Turn off')!.trigger('click')
    await settle()

    expect(putBody(stub.fetchMock)).toEqual({ kind: 'off', url: null, apiKey: null })
    expect(toast.success).toHaveBeenCalledWith('Web search turned off.')
    expect(wrapper.get('#search-kind').text()).toBe('Off')
    expect(wrapper.find('input#search-key').exists()).toBe(false)
    expect(button(wrapper, 'Turn off')).toBeUndefined()
  })

  it('saving_marks_the_tool_list_stale_so_the_agent_pages_note_is_read_again', async () => {
    const client = testQueryClient()
    client.setQueryData(keys.tools.all(), [])
    stubApi({ [GET]: { status: 200, body: off }, [PUT]: { status: 204 } })
    const wrapper = mount(SearchCard, { global: { plugins: [queryPlugin(client)] }, attachTo: document.body })
    await settle()
    expect(client.getQueryState(keys.tools.all())!.isInvalidated).toBe(false)

    await choose(wrapper, 'SearXNG (a server of your own)')
    await wrapper.get('input#search-url').setValue('http://searxng:8080')
    await wrapper.get('form').trigger('submit')
    await settle()

    expect(client.getQueryState(keys.tools.all())!.isInvalidated).toBe(true)
  })

  it('a_failed_first_load_shows_why_and_no_form', async () => {
    stubApi({ [GET]: { status: 500, body: { title: 'It could not be read.' } } })
    const wrapper = mount(SearchCard, { global: { plugins: [queryPlugin(testQueryClient())] }, attachTo: document.body })
    await settle()

    expect(alerts(wrapper)).toEqual(['It could not be read.'])
    expect(wrapper.find('form').exists()).toBe(false)
  })
})
