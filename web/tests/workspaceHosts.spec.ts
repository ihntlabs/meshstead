import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import type { AdminWorkspaceHostView } from '@/features/admin/workspaceHostsApi'
import ExternalHostsTab from '@/features/admin/pages/ExternalHostsTab.vue'
import InfrastructureSafetyPage from '@/features/admin/pages/InfrastructureSafetyPage.vue'
import SandboxPage from '@/features/admin/pages/SandboxPage.vue'
import { useSession } from '@/features/auth/store'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

function makeHost(overrides: Partial<AdminWorkspaceHostView> = {}): AdminWorkspaceHostView {
  return {
    id: 'h1',
    name: 'build-box-01',
    slug: 'build-box-01',
    tokenPrefix: 'msn_ws1',
    os: 'Linux',
    arch: 'x64',
    clientVersion: '0.5.0',
    createdAt: '2026-12-19T00:00:00Z',
    lastSeenAt: '2026-12-19T01:00:00Z',
    online: true,
    inGraceWindow: false,
    paused: false,
    connectedAt: '2026-12-19T01:00:00Z',
    workspacePosture: 'DevToolchain',
    allowGitWorktrees: true,
    scope: {
      roomScope: 'SelectedRooms',
      allowedRoomIds: ['r1', 'r2'],
      allowedBoardIds: ['b1'],
      allowScheduledJobs: false,
      allowSubagents: true,
    },
    workspaceRoots: [
      { alias: 'meshstead', path: '/srv/meshstead', gitRepo: true },
      { alias: 'docs', path: '/srv/docs', gitRepo: false },
    ],
    acpAgents: [
      { slug: 'codex', preset: 'codex', displayName: 'Codex CLI', healthy: true, error: null },
      { slug: 'claude', preset: 'claude', displayName: 'Claude Code', healthy: false, error: 'auth expired' },
    ],
    ...overrides,
  }
}

const healthySandbox = {
  configured: true,
  reachable: true,
  imagePresent: true,
  warnings: [],
  problem: null,
  network: { on: true, since: null, byName: null },
}

const mounted: VueWrapper[] = []

function mountExternalHosts(routes: Record<string, Route>) {
  const stub = stubApi({
    'GET /api/admin/bridges': { status: 200, body: { allowLanBridges: true, bridges: [] } },
    'GET /api/admin/ssh-targets': { status: 200, body: { allowSshWorkspaces: true, allowPersonalSshWorkspaces: true, targets: [] } },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms': {
      status: 200,
      body: [
        { id: 'r1', kind: 'Shared', name: 'Engineering', agents: [], people: [], owner: null, canManage: true, archivedAt: null, archivedBy: null },
        { id: 'r2', kind: 'Shared', name: 'Release', agents: [], people: [], owner: null, canManage: true, archivedAt: null, archivedBy: null },
        { id: 'p1', kind: 'Private', name: 'Private Chat', agents: [], people: [], owner: 'u1', canManage: true, archivedAt: null, archivedBy: null },
      ],
    },
    'GET /api/boards': {
      status: 200,
      body: {
        boards: [
          {
            id: 'b1',
            name: 'Roadmap',
            description: '',
            scope: 'Org',
            roomId: null,
            columnCounts: { Backlog: 0, Ready: 0, InProgress: 0, InReview: 0, Blocked: 0, Done: 0 },
            totalCards: 0,
            settings: { autoDispatch: false, reviewerAgentId: null, coordinatorAgentId: null, maxConcurrentDispatches: 1, maxHandoffsPerCard: 2, denyAndCarryOn: false, workflowRoomId: null },
            createdAt: '2026-12-19T00:00:00Z',
            updatedAt: '2026-12-19T00:00:00Z',
          },
        ],
        assignees: [],
        sharedRooms: [],
      },
    },
    ...routes,
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(ExternalHostsTab, {
    global: { plugins: [pinia, queryPlugin(testQueryClient())] },
    attachTo: document.body,
  })
  mounted.push(wrapper)
  return { wrapper, ...stub }
}

describe('WorkspaceHostsPanel on ExternalHostsTab', () => {
  afterEach(() => {
    while (mounted.length) mounted.pop()?.unmount()
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  it('keeps InfrastructureSafetyPage tabs exact at 4', async () => {
    stubApi({
      'GET /api/admin/sandbox': { status: 200, body: healthySandbox },
      'GET /api/admin/storage': { status: 200, body: { databaseTotalBytes: 1024, measuredTablesBytes: 512, tableCount: 1, tables: [] } },
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
      'GET /api/admin/network': { status: 200, body: [] },
      'GET /api/admin/standing-approvals': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    useSession(pinia).me = { personId: 'p1', displayName: 'Ada', role: 'Admin', orgName: 'Riverside' }
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
    })
    await router.push('/admin/infrastructure?tab=sandbox')
    const wrapper = mount(InfrastructureSafetyPage, {
      global: {
        plugins: [pinia, router, queryPlugin(testQueryClient())],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    mounted.push(wrapper)
    await vi.dynamicImportSettled()
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.findAll('[role="tab"]').map((t) => t.text())).toEqual([
      'Sandbox',
      'Hosts & bridges',
      'Network rules',
      'Approvals',
    ])
  })

  it('keeps SandboxPage focused on Sandbox and links to Hosts & bridges', async () => {
    stubApi({
      'GET /api/admin/sandbox': { status: 200, body: healthySandbox },
      'GET /api/admin/storage': { status: 200, body: { databaseTotalBytes: 1024, measuredTablesBytes: 512, tableCount: 1, tables: [] } },
      'GET /api/admin/workspace-network/grants': { status: 200, body: [] },
      'GET /api/rooms': { status: 200, body: [] },
      'GET /api/people': { status: 200, body: [] },
      'GET /api/agents': { status: 200, body: [] },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const wrapper = mount(SandboxPage, {
      global: {
        plugins: [pinia, queryPlugin(testQueryClient())],
        stubs: { RouterLink: { props: ['to'], template: '<a :href="String(to)"><slot /></a>' } },
      },
    })
    mounted.push(wrapper)
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.find('[data-workspace-hosts-panel]').exists()).toBe(false)
    expect(wrapper.find('[data-ssh-targets-panel]').exists()).toBe(false)
    expect(wrapper.get('[data-hosts-callout]').text()).toContain('Hosts & bridges')
  })

  it('renders paired workspace hosts, toggles kill-switch, and pairs a new host', async () => {
    const hosts = [
      makeHost(),
      makeHost({
        id: 'h2',
        name: 'wsl-builder',
        online: false,
        inGraceWindow: true,
        workspacePosture: 'Unconfined',
        allowGitWorktrees: false,
        workspaceRoots: [],
        acpAgents: [],
      }),
    ]
    const { wrapper, fetchMock } = mountExternalHosts({
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts } },
      'PUT /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: false } },
      'POST /api/admin/workspace-hosts/pair-codes': {
        status: 200,
        body: {
          code: 'MSN-WS-9999',
          expiresAt: '2026-12-19T02:00:00Z',
          serverUrl: 'https://meshstead.example.com',
          cliCommand: 'meshstead-node pair https://meshstead.example.com MSN-WS-9999 --profile workspace-host',
        },
      },
    })
    for (let i = 0; i < 4; i++) await flush()

    const panel = wrapper.get('[data-workspace-hosts-panel]')
    expect(panel.text()).toContain('Workspace Hosts')
    expect(panel.get('[data-workspace-host-row="h1"]').text()).toContain('build-box-01')
    expect(panel.get('[data-workspace-host-row="h1"] [data-host-status]').text()).toBe('Online')
    expect(panel.get('[data-workspace-host-row="h1"] [data-host-posture]').text()).toBe('DevToolchain')
    expect(panel.find('[data-workspace-host-row="h1"] [data-host-root="meshstead"]').exists()).toBe(true)
    expect(panel.find('[data-workspace-host-row="h1"] [data-host-acp="codex"]').exists()).toBe(true)
    expect(panel.get('[data-workspace-host-row="h1"] [data-host-scope-summary]').text()).toBe(
      'Selected rooms (2) · Subagents allowed · Scheduled jobs off · Boards (1)',
    )
    expect(panel.get('[data-workspace-host-row="h2"] [data-host-status]').text()).toBe('Reconnecting')
    expect(panel.get('[data-workspace-host-row="h2"] [data-host-posture]').text()).toBe('Unconfined')

    await panel.get('[data-open-pair-workspace-host]').trigger('click')
    await flush()
    const nameInput = document.querySelector<HTMLInputElement>('[data-workspace-host-name-input]')!
    nameInput.value = 'ci-box'
    nameInput.dispatchEvent(new Event('input'))
    await flush()
    document.querySelector<HTMLButtonElement>('[data-generate-workspace-host-code]')!.click()
    for (let i = 0; i < 4; i++) await flush()

    expect(document.querySelector('[data-workspace-host-pair-code]')?.textContent?.trim()).toBe('MSN-WS-9999')
    expect(document.querySelector('[data-workspace-host-cli-command]')?.textContent).toContain('--profile workspace-host')
    expect(document.body.textContent).toContain('permanently disabled on workspace hosts')

    const post = fetchMock.mock.calls.find(([u, i]) => String(u).includes('/pair-codes') && i?.method === 'POST')
    expect(post).toBeDefined()
    expect(JSON.parse(String(post![1]!.body)).name).toBe('ci-box')

    await panel.get('[data-workspace-hosts-toggle]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    const put = fetchMock.mock.calls.find(([u, i]) => String(u).endsWith('/api/admin/workspace-hosts') && i?.method === 'PUT')
    expect(put).toBeDefined()
    expect(JSON.parse(String(put![1]!.body))).toEqual({ allowWorkspaceHosts: false })
  })

  it('edits host scope, toggles pause, and revokes via ConfirmDialog', async () => {
    const { wrapper, fetchMock } = mountExternalHosts({
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [makeHost()] } },
      'PUT /api/admin/workspace-hosts/h1/scope': {
        status: 200,
        body: {
          roomScope: 'AllOrgRooms',
          allowedRoomIds: [],
          allowedBoardIds: ['b1'],
          allowScheduledJobs: true,
          allowSubagents: true,
        },
      },
      'PUT /api/admin/workspace-hosts/h1/paused': { status: 200, body: { id: 'h1', paused: true } },
      'DELETE /api/admin/workspace-hosts/h1': { status: 204 },
    })
    for (let i = 0; i < 4; i++) await flush()

    await wrapper.get('[data-host-scope-btn="h1"]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    document.querySelector<HTMLButtonElement>('[data-scope-all-rooms]')!.click()
    await flush()
    document.querySelector<HTMLButtonElement>('[data-scope-scheduled-jobs]')!.click()
    await flush()
    document.querySelector<HTMLButtonElement>('[data-save-workspace-host-scope]')!.click()
    for (let i = 0; i < 4; i++) await flush()

    const scopePut = fetchMock.mock.calls.find(([u, i]) => String(u).includes('/h1/scope') && i?.method === 'PUT')
    expect(scopePut).toBeDefined()
    expect(JSON.parse(String(scopePut![1]!.body))).toEqual({
      roomScope: 'AllOrgRooms',
      allowedRoomIds: [],
      allowedBoardIds: ['b1'],
      allowScheduledJobs: true,
      allowSubagents: true,
    })

    await wrapper.get('[data-host-pause-btn="h1"]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    const pausePut = fetchMock.mock.calls.find(([u, i]) => String(u).includes('/h1/paused') && i?.method === 'PUT')
    expect(JSON.parse(String(pausePut![1]!.body))).toEqual({ paused: true })

    await wrapper.get('[data-host-revoke-btn="h1"]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()
    const confirmBtn = document.querySelector<HTMLButtonElement>('[data-testid="confirm-revoke-workspace-host"]')!
    expect(confirmBtn).toBeTruthy()
    confirmBtn.click()
    for (let i = 0; i < 4; i++) await flush()
    const del = fetchMock.mock.calls.find(([u, i]) => String(u).endsWith('/h1') && i?.method === 'DELETE')
    expect(del).toBeDefined()
  })

  it('shows disabled banner when allowWorkspaceHosts is false and empty state when enabled with 0 hosts', async () => {
    const off = mountExternalHosts({
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: false, hosts: [] } },
    })
    for (let i = 0; i < 4; i++) await flush()
    expect(off.wrapper.find('[data-workspace-hosts-disabled]').exists()).toBe(true)
    expect((off.wrapper.get('[data-open-pair-workspace-host]').element as HTMLButtonElement).disabled).toBe(true)
    off.wrapper.unmount()

    const empty = mountExternalHosts({
      'GET /api/admin/workspace-hosts': { status: 200, body: { allowWorkspaceHosts: true, hosts: [] } },
    })
    for (let i = 0; i < 4; i++) await flush()
    expect(empty.wrapper.get('[data-workspace-hosts-empty]').text()).toContain('--profile workspace-host')
  })
})
