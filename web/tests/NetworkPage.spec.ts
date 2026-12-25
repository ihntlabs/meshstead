import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import NetworkPage from '@/features/admin/pages/NetworkPage.vue'
import { flush, queryPlugin, type Route, stubApi, stubApiDeferred, testQueryClient } from './helpers'

type Row = { id: string; host: string; port: number; addresses: string[]; allowedByName: string; allowedAt: string }

const row = (over: Partial<Row> = {}): Row => ({
  id: 'd1',
  host: '10.0.0.20',
  port: 8123,
  addresses: ['10.0.0.20'],
  allowedByName: 'Admin',
  allowedAt: '2026-11-18T09:30:00Z',
  ...over,
})

const mounted: VueWrapper[] = []

/** `deferred`: a "METHOD /path" whose answer is held until `release` is called with it. */
async function mountPage(listing: Route, extra: Record<string, Route> = {}, deferred?: string) {
  const routes = {
    'GET /api/admin/network': listing,
    'GET /api/me/secrets': {
      status: 200,
      body: {
        keyConfigured: true,
        secrets: [
          { name: 'HOMELAB_SSH', kind: 'ssh_key', username: 'root' },
          { name: 'PROXMOX_SSH', kind: 'ssh_key', username: 'root' },
        ],
      },
    },
    // The page sits inside the app shell, which loads the room directory.
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    ...extra,
  } satisfies Record<string, Route>
  const stub = deferred ? stubApiDeferred(routes, deferred) : { ...stubApi(routes), release: undefined }
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/admin/network')
  const wrapper = mount(NetworkPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub }
}

const dialog = () => document.querySelector('[role="alertdialog"], [role="dialog"]') as HTMLElement | null
const dialogButton = (label: string) => [...dialog()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement
const removeButton = (wrapper: VueWrapper, id: string) => wrapper.get(`[data-entry="${id}"] [data-remove]`)

describe('NetworkPage', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('lists_each_address_with_who_allowed_it_and_when', async () => {
    const { wrapper } = await mountPage({ status: 200, body: [row(), row({ id: 'd2', host: '10.0.0.30', port: 8080, allowedByName: 'Other admin', allowedAt: '2026-11-19T09:30:00Z' })] })

    const [first, second] = wrapper.findAll('tr[data-entry]')
    expect(first!.get('[data-address]').text()).toBe('10.0.0.20:8123')
    expect(first!.text()).toContain('Admin')
    expect(first!.text()).toContain(new Date('2026-11-18T09:30:00Z').toLocaleDateString('en-US'))
    expect(second!.get('[data-address]').text()).toBe('10.0.0.30:8080')
    expect(second!.text()).toContain('Other admin')
  })

  it('shows_what_a_name_was_pinned_to_and_nothing_extra_for_an_address', async () => {
    const { wrapper } = await mountPage({
      status: 200,
      body: [
        row(),
        row({ id: 'd2', host: 'ha.lan', port: 8080, addresses: ['10.0.0.30', '10.0.0.31'] }),
        row({ id: 'd3', host: 'db.example.com', port: 5432, addresses: [] }),
      ],
    })

    expect(wrapper.find('[data-entry="d1"] [data-pinned]').exists()).toBe(false)
    expect(wrapper.get('[data-entry="d2"] [data-pinned]').text()).toBe('10.0.0.30, 10.0.0.31')
    expect(wrapper.get('[data-entry="d3"] [data-pinned]').text()).toBe('Public (non-HTTPS port)')
  })

  it('allows_new_addresses_from_the_form', async () => {
    const added = [row({ id: 'd9', host: '10.0.0.12', port: 22, addresses: ['10.0.0.12'] })]
    const listRoute: Route = { status: 200, body: [] }
    const { wrapper, fetchMock } = await mountPage(
      listRoute,
      {
        'GET /api/admin/network': listRoute,
        'POST /api/admin/network': { status: 200, body: added },
      },
    )

    listRoute.body = added
    await wrapper.get('[data-network-endpoints]').setValue('10.0.0.12\n10.0.0.13:2222')
    await wrapper.get('[data-network-default-port]').setValue('22')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const post = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'POST' && String(input).endsWith('/api/admin/network'))
    expect(post).toBeDefined()
    expect(JSON.parse(post![1]!.body as string)).toEqual({
      endpoints: ['10.0.0.12', '10.0.0.13:2222'],
      defaultPort: 22,
    })
    expect(wrapper.get('[data-entry="d9"] [data-address]').text()).toBe('10.0.0.12:22')
  })

  it('says_so_when_there_are_none', async () => {
    const { wrapper } = await mountPage({ status: 200, body: [] })

    expect(wrapper.get('[data-empty]').text()).toBe('No allowed addresses')
    expect(wrapper.text()).toContain('Approved local network addresses and non-HTTPS ports appear here.')
    expect(wrapper.findAll('tr[data-entry]')).toHaveLength(0)
  })

  it('remove_asks_before_it_removes_then_removes_and_reads_the_list_again', async () => {
    const { wrapper, calls } = await mountPage({ status: 200, body: [row()] }, { 'DELETE /api/admin/network/d1': { status: 204 } })

    await removeButton(wrapper, 'd1').trigger('click')
    await flushPromises()

    // The question is on screen, names the address, and nothing has been removed.
    expect(dialog()).not.toBeNull()
    expect(dialog()!.textContent).toContain('Remove 10.0.0.20:8123?')
    expect(dialog()!.textContent).toContain('Connections to this address will be blocked until allowed again by an admin.')
    expect(calls.some((c) => c.startsWith('DELETE'))).toBe(false)

    // Cancel leaves it as it was.
    dialogButton('Cancel').click()
    await flushPromises()
    expect(dialog()).toBeNull()
    expect(calls.some((c) => c.startsWith('DELETE'))).toBe(false)

    // Asked again and confirmed, it is removed and the list is read again.
    await removeButton(wrapper, 'd1').trigger('click')
    await flushPromises()
    dialogButton('Remove').click()
    for (let i = 0; i < 4; i++) await flush()
    expect(calls.filter((c) => c.startsWith('DELETE'))).toEqual(['DELETE /api/admin/network/d1'])
    expect(calls.filter((c) => c === 'GET /api/admin/network')).toHaveLength(2)
  })

  it('removing_the_second_row_sends_the_second_rows_id_and_the_row_goes', async () => {
    const both = [row(), row({ id: 'd2', host: '10.0.0.30', port: 8080 })]
    const { wrapper } = await mountPage({ status: 200, body: both }, { 'DELETE /api/admin/network/d2': { status: 204 } })
    // From here the server answers the list as it is after the removal, and the calls are counted afresh.
    const after = stubApi({
      'GET /api/admin/network': { status: 200, body: [both[0]] },
      'DELETE /api/admin/network/d2': { status: 204 },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })

    await removeButton(wrapper, 'd2').trigger('click')
    await flushPromises()
    expect(dialog()!.textContent).toContain('Remove 10.0.0.30:8080?')
    dialogButton('Remove').click()
    for (let i = 0; i < 4; i++) await flush()

    expect(after.calls.filter((c) => c.startsWith('DELETE'))).toEqual(['DELETE /api/admin/network/d2'])
    expect(wrapper.find('[data-entry="d2"]').exists()).toBe(false)
    expect(wrapper.find('[data-entry="d1"]').exists()).toBe(true)
  })

  it('the_buttons_wait_while_a_removal_is_under_way_and_focus_goes_to_the_list_after', async () => {
    const both = [row(), row({ id: 'd2', host: '10.0.0.30', port: 8080 })]
    const { wrapper, calls, release } = await mountPage({ status: 200, body: both }, {}, 'DELETE /api/admin/network/d1')

    await removeButton(wrapper, 'd1').trigger('click')
    await flushPromises()
    dialogButton('Remove').click()
    for (let i = 0; i < 2; i++) await flush()

    // The removal has not been answered: ConfirmDialog stays busy and no Remove can be pressed, so no second DELETE is sent.
    expect(wrapper.findAll('[data-remove]').map((b) => b.attributes('disabled') !== undefined)).toEqual([true, true])
    expect(dialogButton('Removing…').disabled).toBe(true)
    expect(dialogButton('Cancel').disabled).toBe(true)
    await removeButton(wrapper, 'd2').trigger('click')
    await flushPromises()
    expect(calls.filter((c) => c.startsWith('DELETE'))).toEqual(['DELETE /api/admin/network/d1'])

    // Answered: the dialog closes, the buttons work again, and focus is on the list's region, since the row that was pressed may be gone.
    release!({ status: 204 })
    for (let i = 0; i < 6; i++) await flush()
    expect(dialog()).toBeNull()
    expect(wrapper.findAll('[data-remove]').map((b) => b.attributes('disabled') !== undefined)).toEqual([false, false])
    expect(document.activeElement).toBe(wrapper.get('[data-network-region]').element)
  })

  it('a_refused_removal_keeps_the_row_and_shows_why', async () => {
    const { wrapper } = await mountPage({ status: 200, body: [row()] }, { 'DELETE /api/admin/network/d1': { status: 404, body: { title: 'Not Found' } } })

    await removeButton(wrapper, 'd1').trigger('click')
    await flushPromises()
    dialogButton('Remove').click()
    for (let i = 0; i < 4; i++) await flush()

    // Plain words, not the server's "Not Found".
    expect(wrapper.get('[data-error]').text()).toBe('Could not remove network rule.')
    expect(wrapper.findAll('tr[data-entry]')).toHaveLength(1)
  })

  it('a_failed_load_says_so_instead_of_claiming_there_are_none', async () => {
    const { wrapper } = await mountPage({ status: 500, body: { title: 'The list could not be read.' } })

    expect(wrapper.get('[data-error]').text()).toBe('The list could not be read.')
    expect(wrapper.find('[data-empty]').exists()).toBe(false)
  })

  it('supports_host_inventory_metadata_self_host_opt_in_and_editing', async () => {
    const hostRow = row({
      id: 'd10',
      host: '192.168.1.50',
      port: 22,
      addresses: ['192.168.1.50'],
      alias: 'build-box',
      sshUser: 'ops',
      sshKey: 'HOMELAB_SSH',
      notes: 'Meshstead host',
      allowSelfHost: true,
    } as Partial<Row>)
    const listRoute: Route = { status: 200, body: [] }
    const { wrapper, fetchMock } = await mountPage(
      listRoute,
      {
        'GET /api/admin/network': listRoute,
        'POST /api/admin/network': { status: 200, body: [hostRow] },
        'PUT /api/admin/network/d10': { status: 200, body: { ...hostRow, alias: 'build-box-prod', sshKey: 'PROXMOX_SSH' } },
      },
    )

    listRoute.body = [hostRow]
    await wrapper.get('[data-network-endpoints]').setValue('192.168.1.50:22')
    await wrapper.get('[data-network-alias]').setValue('build-box')
    await wrapper.get('[data-network-ssh-user]').setValue('ops')
    const selects = wrapper.findAllComponents({ name: 'Select' })
    expect(selects.length).toBeGreaterThanOrEqual(1)
    selects[0]!.vm.$emit('update:modelValue', 'HOMELAB_SSH')
    await wrapper.get('[data-network-notes]').setValue('Meshstead host')
    await wrapper.get('[data-network-allow-self-host]').trigger('click')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const post = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'POST' && String(input).endsWith('/api/admin/network'))
    expect(JSON.parse(post![1]!.body as string)).toEqual({
      endpoints: ['192.168.1.50:22'],
      alias: 'build-box',
      sshUser: 'ops',
      sshKey: 'HOMELAB_SSH',
      notes: 'Meshstead host',
      allowSelfHost: true,
    })

    const entry = wrapper.get('[data-entry="d10"]')
    expect(entry.text()).toContain('build-box')
    expect(entry.text()).toContain('ops')
    expect(entry.get('[data-ssh-key-badge]').text()).toBe('key: HOMELAB_SSH')
    expect(entry.text()).toContain('Meshstead host')
    expect(entry.get('[data-self-host-badge]').text()).toBe('This server')

    await entry.get('[data-edit]').trigger('click')
    await flushPromises()
    expect(dialog()!.textContent).toContain('Edit 192.168.1.50:22')
    const aliasInput = dialog()!.querySelector('[data-edit-alias]') as HTMLInputElement
    aliasInput.value = 'build-box-prod'
    aliasInput.dispatchEvent(new Event('input'))
    const allSelects = wrapper.findAllComponents({ name: 'Select' })
    allSelects[allSelects.length - 1]!.vm.$emit('update:modelValue', 'PROXMOX_SSH')
    await flushPromises()
    ;(dialog()!.querySelector('[data-save-edit]') as HTMLButtonElement).click()
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([input, init]) => (init?.method ?? 'GET') === 'PUT' && String(input).endsWith('/api/admin/network/d10'))
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toMatchObject({ alias: 'build-box-prod', sshKey: 'PROXMOX_SSH' })
  })
})
