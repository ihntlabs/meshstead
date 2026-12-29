import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import type { OriginStatusView } from '@/features/admin/api'
import SandboxPage from '@/features/admin/pages/SandboxPage.vue'
import { flush, queryPlugin, type Route, stubApi, stubApiDeferred, testQueryClient } from './helpers'

type Network = {
  on: boolean
  since: string | null
  byName: string | null
  mode?: 'full' | 'allowlist' | 'off'
  presets?: string[]
  allowedHosts?: string[]
  availablePresets?: { id: string; name: string; description: string; patterns: string[] }[]
}
type Machine = { memoryMb: number; totalMemoryMb: number; imageHasContainers: boolean; containersSupported: boolean }
type Isolation = { isolation: 'containers' | 'microvm' | null; isolationReason: string | null; machines: { count: number; reservedMemoryMb: number } | null }
type View = { configured: boolean; reachable: boolean; imagePresent: boolean; warnings: string[]; problem: string | null; network?: Network; machine?: Machine | null; backups?: unknown; origin?: OriginStatusView | null } & Partial<Isolation>

// Never touched: on, with nobody and no time named.
const untouched: Network = { on: true, since: null, byName: null }

const defaultStorage = {
  databaseTotalBytes: 12_582_912,
  measuredTablesBytes: 8_388_608,
  tableCount: 6,
  tables: [
    { tableName: 'mt_events', totalBytes: 4_194_304, tableBytes: 3_145_728, indexBytes: 1_048_576, liveRows: 1200, deadRows: 42, lastAutovacuum: '2026-12-29T04:00:00Z' },
    { tableName: 'mt_doc_artifact', totalBytes: 1_572_864, tableBytes: 1_048_576, indexBytes: 524_288, liveRows: 300, deadRows: 10, lastAutovacuum: null },
    { tableName: 'mt_doc_turnsteprecord', totalBytes: 1_048_576, tableBytes: 786_432, indexBytes: 262_144, liveRows: 800, deadRows: 5, lastAutovacuum: null },
    { tableName: 'mt_doc_providercallrecord', totalBytes: 786_432, tableBytes: 524_288, indexBytes: 262_144, liveRows: 400, deadRows: 2, lastAutovacuum: null },
    { tableName: 'mt_doc_delivery', totalBytes: 524_288, tableBytes: 393_216, indexBytes: 131_072, liveRows: 150, deadRows: 12, lastAutovacuum: null },
    { tableName: 'mt_doc_workcardcommentrecord', totalBytes: 262_144, tableBytes: 131_072, indexBytes: 131_072, liveRows: 80, deadRows: 0, lastAutovacuum: null },
  ],
}

async function mountPage(view: View, storage = defaultStorage) {
  const stub = stubApi({
    'GET /api/admin/sandbox': { status: 200, body: { network: untouched, ...view } },
    'GET /api/admin/storage': { status: 200, body: storage },
    'GET /api/admin/workspace-network/grants': { status: 200, body: [] },
    'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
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

const PUT = 'PUT /api/admin/workspace-network'
const GET = 'GET /api/admin/sandbox'
const healthy = { configured: true, reachable: true, imagePresent: true, warnings: [], problem: null }

/** Mounts the page with the switch as given; the next read of the sandbox view answers `after`, and the PUT answers `put`. */
async function mountSwitch(network: Network, put: Route, after: Network = network) {
  let reads = 0
  const stub = stubApi({ 'GET /api/admin/storage': { status: 200, body: defaultStorage }, 'GET /api/rooms': { status: 200, body: [] }, 'GET /api/people': { status: 200, body: [] }, 'GET /api/agents': { status: 200, body: [] }, 'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } }, [PUT]: put })
  const base = stub.fetchMock.getMockImplementation()!
  stub.fetchMock.mockImplementation(async (input, init) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    if ((init?.method ?? 'GET') === 'GET' && url.pathname === '/api/admin/sandbox') {
      const body = { ...healthy, network: reads++ === 0 ? network : after }
      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    return base(input, init)
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(SandboxPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, ...stub, reads: () => reads }
}
// The Copy table's sentences, written out here so a change to the card's words fails a spec.
const MEANS =
  'When enabled, agent commands can reach the public internet (package installs, git over HTTPS, downloads, and public APIs) without per-request approval. Local network hosts and non-HTTPS ports stay blocked unless explicitly allowed in Infrastructure & Safety → Network rules.'
const ACCEPTS =
  'An agent reading untrusted content could exfiltrate conversation or workspace data (including shared room files) to external hosts or act from this server’s IP address.'
const puts = (fetchMock: ReturnType<typeof stubApi>['fetchMock']) => fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
const toggle = (wrapper: ReturnType<typeof mount>) => wrapper.get('[data-network-toggle]')

describe('SandboxPage', () => {
  beforeEach(() => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
  })
  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('says_so_when_it_is_not_set_up', async () => {
    const { wrapper } = await mountPage({ configured: false, reachable: false, imagePresent: false, warnings: [], problem: null })

    expect(wrapper.get('[data-status]').text()).toBe('Not configured. Agents cannot run commands or store workspace files until enabled.')
    expect(wrapper.findAll('[data-warning]')).toHaveLength(0)
    // The switch is the org's, not the sandbox's: it can be changed while the sandbox is down.
    expect(wrapper.get('[data-network-toggle]').text()).toBe('Turn off')
  })

  it('shows_the_last_night_of_workspace_backups_in_the_sandboxs_own_time', async () => {
    const base = { configured: true, reachable: true, imagePresent: true, warnings: [], problem: null }
    const night = await mountPage({ ...base, backups: { night: '2026-11-28', finishedAt: '2026-11-29T00:12:07-05:00', copied: 4, unchanged: 1, skipped: 0, failed: 0, hour: 23 } })
    // A night that started at 23:30 and finished after midnight: the finish's own date and time.
    expect(night.wrapper.get('[data-backups]').text()).toBe('Workspace backups: 2026-11-29 00:12, 4 copied, 1 unchanged, 0 skipped, 0 failed.')
    vi.unstubAllGlobals()
    const none = await mountPage({ ...base, backups: { night: null, finishedAt: null, copied: 0, unchanged: 0, skipped: 0, failed: 0, hour: 3 } })
    expect(none.wrapper.get('[data-backups]').text()).toBe('Workspace backups: none yet (nightly at 03:30).')
  })

  it('says_connected_when_it_reaches_and_the_image_is_there', async () => {
    const { wrapper } = await mountPage({ configured: true, reachable: true, imagePresent: true, warnings: [], problem: null })

    expect(wrapper.get('[data-status]').text()).toBe('Connected.')
  })

  it('says_so_when_the_image_is_missing', async () => {
    const { wrapper } = await mountPage({ configured: true, reachable: true, imagePresent: false, warnings: [], problem: null })

    expect(wrapper.get('[data-status]').text()).toBe('Connected, but the agent container image is missing. Build it as the sandbox user.')
  })

  it('says_what_to_run_when_the_microvm_root_image_is_missing', async () => {
    const { wrapper } = await mountPage({ configured: true, reachable: true, imagePresent: false, isolation: 'microvm', warnings: [], problem: null })

    expect(wrapper.get('[data-status]').text()).toBe('Connected, but the microVM boot image is missing. Run sudo deploy/setup.sh.')
  })

  it('says_workspace_tools_are_off_when_the_sandbox_has_no_backend', async () => {
    // A sandbox with no KVM: it answers, runs no backend (no isolation, no image), and its one warning says why.
    const why = 'No KVM here (/dev/kvm is not given to the sandbox), so workspace tools are off. Meshstead runs everything else.'
    const { wrapper } = await mountPage({ configured: true, reachable: true, imagePresent: false, isolation: null, warnings: [why], problem: null })

    expect(wrapper.get('[data-status]').text()).toBe(`Workspace tools are off: ${why}`)
  })

  it('says_so_when_it_cannot_be_reached', async () => {
    const { wrapper } = await mountPage({ configured: true, reachable: false, imagePresent: false, warnings: [], problem: "The sandbox can't be reached." })

    expect(wrapper.get('[data-status]').text()).toBe("Unreachable: The sandbox can't be reached. Check docker compose logs sandbox.")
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

  it('a_warning_is_shown_as_text_never_as_markup', async () => {
    const markup = '<img src=x onerror="window.__injected = true"> <b>bold</b> MESHSTEAD_HOST_ADDRESSES'
    const { wrapper } = await mountPage({ configured: true, reachable: false, imagePresent: false, warnings: [markup], problem: "The sandbox can't be reached." })

    // Shown while the sandbox is down too: a warning from the core is not the sandbox's to answer.
    const warnings = wrapper.findAll('[data-warning]')
    expect(warnings.map((p) => p.text())).toEqual([markup])
    expect(warnings[0].element.children).toHaveLength(0)
    expect(wrapper.find('img').exists()).toBe(false)
    expect(wrapper.find('b').exists()).toBe(false)
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    stubApi({
      'GET /api/admin/sandbox': { status: 500, body: { title: 'The status could not be read.' } },
      'GET /api/admin/storage': { status: 200, body: defaultStorage },
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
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

  it('shows_on_by_default', async () => {
    const { wrapper } = await mountPage(healthy)

    expect(wrapper.get('[data-network] h2').text()).toBe('Workspace network')
    expect(wrapper.get('[data-network-state]').text()).toBe('On (default)')
    expect(wrapper.get('[data-network-about]').text()).toBe('Workspace commands can reach the public internet.')
    // On is the default, so what it accepts is shown while it is on; what turning it on means is not.
    expect(wrapper.get('[data-network-accepts]').text()).toBe(ACCEPTS)
    expect(wrapper.find('[data-network-means]').exists()).toBe(false)
    expect(toggle(wrapper).text()).toBe('Turn off')
    expect(wrapper.get('[data-network]').text()).toContain('Turning off closes all active connections immediately.')
  })

  it('names_who_and_when', async () => {
    const { wrapper } = await mountPage({ ...healthy, network: { on: true, since: '2026-11-03T15:00:00Z', byName: 'Ada' } })

    expect(wrapper.get('[data-network-state]').text()).toBe('On since 11/3/2026, by Ada')
  })

  it('turning_off_sends_off_and_the_view_is_read_again', async () => {
    const { wrapper, fetchMock, reads } = await mountSwitch(untouched, { status: 204 }, { on: false, since: '2026-11-03T15:00:00Z', byName: 'Ada' })

    await toggle(wrapper).trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(puts(fetchMock).map(([, init]) => JSON.parse(init!.body as string))).toEqual([{ on: false }])
    expect(reads()).toBe(2)
    expect(wrapper.get('[data-network-state]').text()).toBe('Off since 11/3/2026, by Ada')
    expect(toggle(wrapper).text()).toBe('Turn on')
    expect(wrapper.get('[data-network-about]').text()).toBe('Workspace commands cannot access the internet. Agents can still fetch public web pages with the web fetch tool.')
    expect(toast.success).toHaveBeenCalledWith('Workspace network is off. Open connections were closed.')
    // A disabled button drops focus, so the card puts it back on the button it just changed.
    expect(document.activeElement).toBe(toggle(wrapper).element)
  })

  it('turning_on_sends_on', async () => {
    const { wrapper, fetchMock } = await mountSwitch({ on: false, since: '2026-11-03T15:00:00Z', byName: 'Ada' }, { status: 204 }, untouched)

    // Off says what turning it on means and what it accepts, as text next to the one button.
    expect(wrapper.get('[data-network-means]').text()).toBe(MEANS)
    expect(wrapper.get('[data-network-accepts]').text()).toBe(ACCEPTS)
    await toggle(wrapper).trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(puts(fetchMock).map(([, init]) => JSON.parse(init!.body as string))).toEqual([{ on: true }])
    expect(toast.success).toHaveBeenCalledWith('Workspace network is on.')
    // On again: the words about turning it on are gone; what it accepts stays.
    expect(wrapper.find('[data-network-means]').exists()).toBe(false)
    expect(wrapper.get('[data-network-accepts]').text()).toBe(ACCEPTS)
  })

  it('the_button_is_disabled_while_the_request_is_pending', async () => {
    const stub = stubApiDeferred(
      { [GET]: { status: 200, body: { ...healthy, network: untouched } }, 'GET /api/admin/storage': { status: 200, body: defaultStorage }, 'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } }, 'GET /api/rooms': { status: 200, body: [] }, 'GET /api/people': { status: 200, body: [] }, 'GET /api/agents': { status: 200, body: [] }, [PUT]: { status: 204 } },
      PUT,
    )
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(SandboxPage, { global: { plugins: [pinia, queryPlugin(testQueryClient())] }, attachTo: document.body })
    for (let i = 0; i < 4; i++) await flush()

    await toggle(wrapper).trigger('click')
    await flush()
    expect((toggle(wrapper).element as HTMLButtonElement).disabled).toBe(true)
    await toggle(wrapper).trigger('click')
    expect(stub.calls.filter((c) => c === PUT)).toHaveLength(1)

    stub.release({ status: 204 })
    for (let i = 0; i < 4; i++) await flush()
    expect((toggle(wrapper).element as HTMLButtonElement).disabled).toBe(false)
  })

  it('a_change_at_the_same_moment_says_so_and_shows_where_it_stands', async () => {
    const { wrapper, reads } = await mountSwitch(untouched, { status: 409, body: { title: 'Conflict', detail: 'This changed while it was being saved. Reload and try again.' } }, { on: false, since: '2026-11-03T15:00:00Z', byName: 'Ada' })

    await toggle(wrapper).trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-network-error]').text()).toBe('Settings changed concurrently. Refreshed with the latest state.')
    expect(reads()).toBe(2)
    expect(wrapper.get('[data-network-state]').text()).toBe('Off since 11/3/2026, by Ada')
    expect(toast.success).not.toHaveBeenCalled()
    // Not stuck: the button can be pressed again.
    expect((toggle(wrapper).element as HTMLButtonElement).disabled).toBe(false)
  })

  it('the_sandbox_page_shows_machine_memory', async () => {
    const machine = { memoryMb: 2048, totalMemoryMb: 8192, imageHasContainers: true, containersSupported: true }
    const { wrapper } = await mountPage({ ...healthy, machine })

    expect(wrapper.get('[data-machine-memory]').text()).toBe('Each machine: 2048 MB')
    expect(wrapper.get('[data-machine-total]').text()).toBe('All machines: 8192 MB')
    // The status line itself is unchanged.
    expect(wrapper.get('[data-status]').text()).toBe('Connected.')
  })

  it('the_total_line_is_left_out_when_no_total_is_set', async () => {
    const { wrapper } = await mountPage({ ...healthy, machine: { memoryMb: 4096, totalMemoryMb: 0, imageHasContainers: true, containersSupported: true } })

    expect(wrapper.get('[data-machine-memory]').text()).toBe('Each machine: 4096 MB')
    expect(wrapper.find('[data-machine-total]').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('All machines')
  })

  it('no_machine_lines_without_machine_info', async () => {
    // A sandbox from before it, one that cannot be reached, or none set up: nothing to say about its machines.
    for (const view of [{ ...healthy, machine: null }, { ...healthy }, { ...healthy, reachable: false, imagePresent: false, problem: "The sandbox can't be reached." }]) {
      const { wrapper } = await mountPage(view)
      expect(wrapper.find('[data-machine-memory]').exists()).toBe(false)
      expect(wrapper.find('[data-machine-total]').exists()).toBe(false)
      wrapper.unmount()
    }
  })

  it('the_disk_warning_is_shown_once_from_the_warnings_list', async () => {
    const disk = '3 machines use more than 10 GB of disk each (40 GB in all). Deleting a chat deletes its machine; an undo keeps it.'
    const { wrapper } = await mountPage({ ...healthy, warnings: [disk], machine: { memoryMb: 2048, totalMemoryMb: 0, imageHasContainers: true, containersSupported: true } })

    expect(wrapper.findAll('[data-warning]').map((p) => p.text())).toEqual([disk])
    expect(wrapper.text().split('Deleting a chat deletes its machine').length - 1).toBe(1)
  })

  it('the_page_names_the_isolation_the_reason_and_the_machines', async () => {
    const reason = 'microVMs are not set up on this computer. Run deploy/vm/setup.sh, which sets them up where this computer supports KVM.'
    const containers = await mountPage({ ...healthy, isolation: 'containers', isolationReason: reason, machines: { count: 1, reservedMemoryMb: 2048 } })
    expect(containers.wrapper.get('[data-isolation]').text()).toBe('Isolation: container (shared kernel; personal or trusted team)')
    expect(containers.wrapper.get('[data-isolation-reason]').text()).toBe(reason)
    expect(containers.wrapper.get('[data-machines-running]').text()).toBe('Running now: 1 machine, 2048 MB reserved')
    containers.wrapper.unmount()

    const vm = await mountPage({ ...healthy, isolation: 'microvm', isolationReason: 'Every microVM check passed on this computer.', machines: { count: 3, reservedMemoryMb: 7680 } })
    expect(vm.wrapper.get('[data-isolation]').text()).toBe('Isolation: microVM')
    expect(vm.wrapper.get('[data-isolation-reason]').text()).toBe('Every microVM check passed on this computer.')
    expect(vm.wrapper.get('[data-machines-running]').text()).toBe('Running now: 3 machines, 7680 MB reserved')
  })

  it('no_isolation_lines_when_the_sandbox_does_not_say', async () => {
    // A sandbox from before it, one that cannot be reached, or none set up: nothing to say about what its machines are.
    for (const view of [{ ...healthy }, { ...healthy, isolation: null, isolationReason: null, machines: null }, { ...healthy, reachable: false, imagePresent: false, problem: "The sandbox can't be reached." }]) {
      const { wrapper } = await mountPage(view)
      expect(wrapper.find('[data-isolation]').exists()).toBe(false)
      expect(wrapper.find('[data-isolation-reason]').exists()).toBe(false)
      expect(wrapper.find('[data-machines-running]').exists()).toBe(false)
      wrapper.unmount()
    }
  })

  it('can_configure_and_save_an_allowlist_with_presets_and_custom_hosts', async () => {
    const availablePresets = [
      { id: 'packages', name: 'Package registries', description: 'npm, PyPI, NuGet', patterns: ['pypi.org'] },
      { id: 'github', name: 'GitHub', description: 'GitHub repositories and API', patterns: ['github.com'] },
    ]
    const initial: Network = { on: true, since: null, byName: null, mode: 'full', presets: [], allowedHosts: [], availablePresets }
    const after: Network = {
      on: true,
      since: '2026-12-03T15:00:00Z',
      byName: 'Ada',
      mode: 'allowlist',
      presets: ['packages'],
      allowedHosts: ['api.openai.com', '*.example.internal'],
      availablePresets,
    }
    const { wrapper, fetchMock } = await mountSwitch(initial, { status: 204 }, after)

    await wrapper.get('[data-network-restrict]').trigger('click')
    await wrapper.get('[data-network-preset="packages"]').trigger('click')
    await wrapper.get('[data-network-hosts]').setValue('api.openai.com\n*.example.internal')
    await wrapper.get('[data-network-save-allowlist]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(puts(fetchMock).map(([, init]) => JSON.parse(init!.body as string))).toEqual([
      { mode: 'allowlist', presets: ['packages'], allowedHosts: ['api.openai.com', '*.example.internal'] },
    ])
    expect(wrapper.get('[data-network-state]').text()).toBe('Allow-list since 12/3/2026, by Ada')
    expect(wrapper.get('[data-network-about]').text()).toContain('enabled presets and custom domain entries')
  })

  it('can_switch_from_allowlist_back_to_full_internet', async () => {
    const initial: Network = {
      on: true,
      since: '2026-12-03T15:00:00Z',
      byName: 'Ada',
      mode: 'allowlist',
      presets: ['github'],
      allowedHosts: ['api.openai.com'],
      availablePresets: [{ id: 'github', name: 'GitHub', description: 'GitHub', patterns: ['github.com'] }],
    }
    const after: Network = { on: true, since: '2026-12-03T16:00:00Z', byName: 'Ada', mode: 'full', presets: ['github'], allowedHosts: ['api.openai.com'] }
    const { wrapper, fetchMock } = await mountSwitch(initial, { status: 204 }, after)

    expect(wrapper.get('[data-network-state]').text()).toBe('Allow-list since 12/3/2026, by Ada')
    await wrapper.get('[data-network-full]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(puts(fetchMock).map(([, init]) => JSON.parse(init!.body as string))).toEqual([{ mode: 'full' }])
    expect(wrapper.get('[data-network-state]').text()).toBe('On since 12/3/2026, by Ada')
  })

  it('shows_validation_error_when_saving_invalid_allowlist_hosts', async () => {
    const initial: Network = {
      on: true,
      since: null,
      byName: null,
      mode: 'allowlist',
      presets: [],
      allowedHosts: [],
      availablePresets: [{ id: 'packages', name: 'Package registries', description: 'npm', patterns: ['pypi.org'] }],
    }
    const { wrapper } = await mountSwitch(initial, { status: 400, body: { title: '"*.com" is too broad; include at least two domain labels after *.' } }, initial)

    await wrapper.get('[data-network-hosts]').setValue('*.com')
    await wrapper.get('[data-network-save-allowlist]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.get('[data-network-error]').text()).toBe('"*.com" is too broad; include at least two domain labels after *.')
  })

  it('renders OriginStatusCard with localhost preview origin and srcdoc baseline', async () => {
    vi.stubGlobal('isSecureContext', true)
    const { wrapper } = await mountPage({
      ...healthy,
      origin: {
        publicUrl: 'http://localhost:8080',
        isHttps: false,
        previewEnabled: true,
        previewWildcard: true,
        previewOrigin: 'http://*.preview.localhost:8080',
      },
    })

    expect(wrapper.get('[data-origin-public-url]').text()).toContain('http://localhost:8080')
    expect(wrapper.get('[data-origin-preview]').text()).toContain('http://*.preview.localhost:8080')
    expect(wrapper.get('[data-origin-apps]').text()).toContain('srcdoc')
    expect(wrapper.find('[data-insecure-context-notice]').exists()).toBe(false)
    expect(wrapper.find('[data-preview-disabled-hint]').exists()).toBe(false)
  })

  it('shows insecure context notice over plain HTTP on non-localhost and preview hint when secure without preview origin', async () => {
    vi.stubGlobal('isSecureContext', false)
    const { wrapper: insecure } = await mountPage({
      ...healthy,
      origin: {
        publicUrl: 'https://meshstead.home',
        isHttps: true,
        previewEnabled: false,
        previewWildcard: false,
        previewOrigin: null,
      },
    })
    const notice = insecure.get('[data-insecure-context-notice]').text()
    expect(notice).toContain('passkeys')
    expect(notice).toContain('voice/microphone')
    expect(notice).toContain('clipboard')
    expect(notice).toContain('tailscale serve')
    expect(notice).toContain('srcdoc')
    insecure.unmount()

    vi.stubGlobal('isSecureContext', true)
    const { wrapper: secureNoPreview } = await mountPage({
      ...healthy,
      origin: {
        publicUrl: 'https://meshstead.example.org',
        isHttps: true,
        previewEnabled: false,
        previewWildcard: false,
        previewOrigin: null,
      },
    })
    expect(secureNoPreview.find('[data-insecure-context-notice]').exists()).toBe(false)
    expect(secureNoPreview.get('[data-preview-disabled-hint]').text()).toContain('Meshstead:Preview:PublicUrl')
  })

  it('renders DatabaseStorageCard, expands past top 5 tables, and refreshes on demand', async () => {
    const { wrapper, fetchMock } = await mountPage(healthy)

    expect(wrapper.get('[data-storage-db-total]').text()).toBe('12.0 MB')
    expect(wrapper.get('[data-storage-tables-total]').text()).toBe('8.00 MB')
    expect(wrapper.get('[data-storage-table-count]').text()).toBe('6')
    expect(wrapper.findAll('[data-storage-row]')).toHaveLength(5)
    expect(wrapper.get('[data-storage-expand]').text()).toBe('Show all 6 tables')

    await wrapper.get('[data-storage-expand]').trigger('click')
    expect(wrapper.findAll('[data-storage-row]')).toHaveLength(6)
    expect(wrapper.get('[data-storage-expand]').text()).toBe('Show top 5 tables')

    const beforeCalls = fetchMock.mock.calls.filter(([input]) => String(input).includes('/api/admin/storage')).length
    await wrapper.get('[data-storage-refresh]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    const afterCalls = fetchMock.mock.calls.filter(([input]) => String(input).includes('/api/admin/storage')).length
    expect(afterCalls).toBe(beforeCalls + 1)
  })
})
