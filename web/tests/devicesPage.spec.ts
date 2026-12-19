import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import OrgSettingsTab from '@/features/admin/components/OrgSettingsTab.vue'
import { useSession } from '@/features/auth/store'
import DevicesPage from '@/features/settings/pages/DevicesPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

function makePinia(role: 'Member' | 'Admin' = 'Member') {
  const pinia = createPinia()
  setActivePinia(pinia)
  const session = useSession(pinia)
  session.me = { personId: 'p1', displayName: 'Alex', role, orgName: 'Riverside' }
  return pinia
}

async function mountDevices(routes: Record<string, Route>) {
  const { calls } = stubApi({
    'GET /api/skills/unread': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
    'GET /api/rooms': { status: 200, body: [] },
    ...routes,
  })
  const pinia = makePinia('Member')
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
  await router.push('/settings/devices')
  const wrapper = mount(DevicesPage, {
    global: {
      plugins: [pinia, router, queryPlugin(testQueryClient())],
      stubs: {
        AppShell: { template: '<div data-app-shell><slot /></div>' },
        Dialog: { props: ['open'], template: '<div v-if="open"><slot /></div>' },
        DialogContent: { template: '<div data-dialog-content><slot /></div>' },
        DialogHeader: { template: '<div><slot /></div>' },
        DialogTitle: { template: '<h2><slot /></h2>' },
        DialogDescription: { template: '<p><slot /></p>' },
        DialogFooter: { template: '<div><slot /></div>' },
        ConfirmDialog: {
          props: ['open', 'title'],
          emits: ['confirm', 'update:open'],
          template: '<div v-if="open" data-confirm-dialog><button data-confirm-yes @click="$emit(\'confirm\')">Yes</button></div>',
        },
      },
    },
  })
  await flush()
  await flush()
  return { wrapper, calls }
}

describe('Settings -> Devices page & Admin AllowPersonalDevices toggle', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('generates a copyable 1-command pairing snippet and renders device posture', async () => {
    const { wrapper, calls } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd1',
              name: 'Work Laptop',
              slug: 'work-laptop',
              tokenPrefix: 'msn_abcdef12',
              os: 'Linux 6.6',
              arch: 'Arm64',
              clientVersion: '0.1.0-phase1',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'AllowInRoots',
              shellPosture: 'Off',
              screenPosture: 'Ask',
              allowedRootCount: 2,
              connectedAt: '2026-12-12T12:00:00Z',
            },
          ],
        },
      },
      'POST /api/me/devices/pair-codes': {
        status: 200,
        body: {
          code: 'MSN-ABCD-EFGH',
          expiresAt: '2026-12-12T12:05:00Z',
          serverUrl: 'https://meshstead.local',
          command: 'meshstead-node pair https://meshstead.local --code MSN-ABCD-EFGH',
        },
      },
      'PUT /api/me/devices/d1/paused': {
        status: 200,
        body: { id: 'd1', paused: true },
      },
    })

    expect(wrapper.text()).toContain('Work Laptop')
    expect(wrapper.text()).toContain('Online')
    expect(wrapper.get('[data-device-posture]').text()).toContain('Files: Allow in roots (2 allowed roots)')
    expect(wrapper.get('[data-device-posture]').text()).toContain('Shell: Off')
    expect(wrapper.get('[data-device-posture]').text()).toContain('Screen: Ask locally')

    await wrapper.get('[data-toggle-pause-device]').trigger('click')
    await flush()
    expect(calls).toContain('PUT /api/me/devices/d1/paused')

    // Pairing wizard is collapsed while devices exist; expand via Pair a device toggle.
    expect(wrapper.find('[data-device-pair-panel]').exists()).toBe(false)
    await wrapper.get('[data-toggle-pair-panel]').trigger('click')
    await wrapper.get('[data-device-pair-panel] input').setValue('Work Laptop')
    await wrapper.get('[data-device-pair-panel] form').trigger('submit')
    await flush()
    expect(wrapper.get('[data-pair-command]').text()).toContain('meshstead-node pair https://meshstead.local --code MSN-ABCD-EFGH')
    expect(wrapper.get('[data-open-pair-deeplink]').attributes('href')).toBe(
      'meshstead://pair?server=https%3A%2F%2Fmeshstead.local&code=MSN-ABCD-EFGH&name=Work+Laptop',
    )
    expect(calls).toContain('POST /api/me/devices/pair-codes')
  })

  it('renames and revokes a paired device', async () => {
    const { wrapper, calls } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd1',
              name: 'Old Name',
              slug: 'old-name',
              tokenPrefix: 'msn_12345678',
              os: 'macOS',
              arch: 'Arm64',
              clientVersion: '0.1.0-phase1',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: null,
              online: false,
              inGraceWindow: false,
              filesPosture: 'Ask',
              shellPosture: 'Off',
              allowedRootCount: 0,
              connectedAt: null,
            },
          ],
        },
      },
      'PATCH /api/me/devices/d1': {
        status: 200,
        body: { id: 'd1', name: 'New Name', slug: 'new-name' },
      },
      'DELETE /api/me/devices/d1': { status: 204 },
    })

    await wrapper.get('[data-rename-device]').trigger('click')
    await flush()
    await wrapper.get('[data-dialog-content] input').setValue('New Name')
    await wrapper.get('[data-dialog-content] form').trigger('submit')
    await flush()
    expect(calls).toContain('PATCH /api/me/devices/d1')

    await wrapper.get('[data-revoke-device]').trigger('click')
    await flush()
    await wrapper.get('[data-confirm-yes]').trigger('click')
    await flush()
    expect(calls).toContain('DELETE /api/me/devices/d1')
  })

  it('shows disabled banner and disables pairing when org disallows personal devices', async () => {
    const { wrapper } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: { allowPersonalDevices: false, devices: [] },
      },
    })

    expect(wrapper.find('[data-org-disabled-banner]').exists()).toBe(true)
    expect((wrapper.get('[data-generate-pair-code]').element as HTMLButtonElement).disabled).toBe(true)
  })

  it('toggles AllowPersonalDevices from OrgSettingsTab', async () => {
    const { calls } = stubApi({
      'GET /api/admin/org': { status: 200, body: { id: 'org1', name: 'Riverside', allowPersonalDevices: true } },
      'PUT /api/admin/personal-devices': { status: 200, body: { allowPersonalDevices: false } },
    })
    const pinia = makePinia('Admin')
    const wrapper = mount(OrgSettingsTab, {
      global: { plugins: [pinia, queryPlugin(testQueryClient())] },
    })
    await flush()
    await flush()

    const checkbox = wrapper.get('[data-allow-personal-devices]')
    expect(checkbox.attributes('data-state')).toBe('checked')
    await checkbox.trigger('click')
    await flush()
    expect(calls).toContain('PUT /api/admin/personal-devices')
  })

  it('renders the install meshstead-node card with OS toggle, copyable command, GitHub Releases link, and CUA details', async () => {
    const write = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', {
      value: { write },
      configurable: true,
    })
    Object.defineProperty(navigator, 'permissions', {
      value: {
        query: vi.fn().mockResolvedValue({
          state: 'granted',
          addEventListener: vi.fn(),
          removeEventListener: vi.fn(),
        }),
      },
      configurable: true,
    })
    vi.stubGlobal(
      'ClipboardItem',
      class {
        items: Record<string, Blob>
        constructor(items: Record<string, Blob>) {
          this.items = items
        }
      },
    )

    const { wrapper } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: { allowPersonalDevices: true, devices: [] },
      },
    })

    const installCard = wrapper.get('[data-install-node-card]')
    expect(installCard.text()).toContain('1. Install meshstead-node')
    expect(wrapper.text()).toContain('2. Pair a device')

    const windowsTab = wrapper.get('[data-install-tab="windows"]')
    const macosTab = wrapper.get('[data-install-tab="macos"]')
    const linuxTab = wrapper.get('[data-install-tab="linux"]')
    expect(windowsTab.attributes('role')).toBe('tab')
    expect(macosTab.attributes('role')).toBe('tab')
    expect(linuxTab.attributes('role')).toBe('tab')
    expect(linuxTab.attributes('aria-selected')).toBe('true')
    expect(windowsTab.attributes('aria-selected')).toBe('false')

    expect(wrapper.get('[data-install-command]').text()).toBe(
      'curl -fsSL https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.sh | sh',
    )

    const releasesLink = wrapper.get('[data-github-releases-link]')
    expect(releasesLink.attributes('href')).toBe('https://github.com/jeffcj/meshstead-releases/releases')
    expect(releasesLink.attributes('target')).toBe('_blank')
    expect(releasesLink.attributes('rel')).toBe('noopener noreferrer')
    expect(installCard.text()).toContain('SHA256SUMS.txt')

    const cuaDetails = wrapper.get('[data-cua-install-details]')
    expect(cuaDetails.text()).toContain('Optional desktop control (CUA)')
    expect(cuaDetails.text()).toContain('https://cua.ai/driver/install.sh')
    expect(cuaDetails.text()).toContain('meshstead-node cua doctor')
    expect(cuaDetails.text()).toContain('meshstead-node policy set-cua lease')

    // Switching to macOS shows the GitHub releases installer link
    await macosTab.trigger('click')
    expect(macosTab.attributes('aria-selected')).toBe('true')
    expect(wrapper.get('[data-desktop-download-link]').text()).toContain('View macOS installer on GitHub')

    // Switching to Windows shows the GitHub releases installer link + CLI fallback
    await windowsTab.trigger('click')
    expect(linuxTab.attributes('aria-selected')).toBe('false')
    expect(windowsTab.attributes('aria-selected')).toBe('true')
    expect(wrapper.get('[data-desktop-download-link]').text()).toContain('View Windows installer on GitHub')
    expect(wrapper.get('[data-install-command]').text()).toBe(
      'irm https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.ps1 | iex',
    )
    expect(wrapper.get('[data-cua-setup-commands]').text()).toContain('https://cua.ai/driver/install.ps1')

    const copyBtn = wrapper.get('[data-copy-install-command]')
    expect(copyBtn.text()).toContain('Copy command')
    await copyBtn.trigger('click')
    await flush()
    expect(write).toHaveBeenCalledTimes(1)
    const copiedItem = write.mock.calls[0]?.[0]?.[0] as { items: Record<string, Blob | string> }
    const plain = copiedItem.items['text/plain']
    const copiedText = typeof plain === 'string' ? plain : await new Response(plain).text()
    expect(copiedText).toBe(
      'irm https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.ps1 | iex',
    )
    expect(copyBtn.text()).toContain('Copied')
  })

  it('auto-selects Windows install tab when userAgent indicates Windows', async () => {
    const originalUa = navigator.userAgent
    Object.defineProperty(navigator, 'userAgent', {
      value: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36',
      configurable: true,
    })

    try {
      const { wrapper } = await mountDevices({
        'GET /api/me/devices': {
          status: 200,
          body: { allowPersonalDevices: true, devices: [] },
        },
      })

      expect(wrapper.get('[data-install-tab="windows"]').attributes('aria-selected')).toBe('true')
      expect(wrapper.get('[data-install-command]').text()).toBe(
        'irm https://raw.githubusercontent.com/jeffcj/meshstead-releases/main/scripts/install-node.ps1 | iex',
      )
    } finally {
      Object.defineProperty(navigator, 'userAgent', {
        value: originalUa,
        configurable: true,
      })
    }
  })

  it('surfaces cuaPosture Lease and Ask in device posture summary while hiding Off or omitted', async () => {
    const { wrapper } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd-lease',
              name: 'Lease Workstation',
              slug: 'lease-workstation',
              tokenPrefix: 'msn_lease123',
              os: 'macOS 15',
              arch: 'Arm64',
              clientVersion: '0.4.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'AllowInRoots',
              shellPosture: 'Ask',
              cuaPosture: 'Lease',
              allowedRootCount: 1,
              connectedAt: '2026-12-12T12:00:00Z',
            },
            {
              id: 'd-ask',
              name: 'Ask Laptop',
              slug: 'ask-laptop',
              tokenPrefix: 'msn_ask12345',
              os: 'Linux',
              arch: 'X64',
              clientVersion: '0.4.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'Off',
              shellPosture: 'Off',
              cuaPosture: 'Ask',
              allowedRootCount: 0,
              connectedAt: '2026-12-12T12:00:00Z',
            },
            {
              id: 'd-off',
              name: 'Off Laptop',
              slug: 'off-laptop',
              tokenPrefix: 'msn_off12345',
              os: 'Linux',
              arch: 'X64',
              clientVersion: '0.4.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'Ask',
              shellPosture: 'Off',
              cuaPosture: 'Off',
              allowedRootCount: 0,
              connectedAt: '2026-12-12T12:00:00Z',
            },
            {
              id: 'd-omitted',
              name: 'Omitted Laptop',
              slug: 'omitted-laptop',
              tokenPrefix: 'msn_omit1234',
              os: 'Linux',
              arch: 'X64',
              clientVersion: '0.4.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: false,
              inGraceWindow: false,
              filesPosture: 'Ask',
              shellPosture: 'Off',
              allowedRootCount: 0,
              connectedAt: null,
            },
          ],
        },
      },
    })

    expect(wrapper.get('[data-device-id="d-lease"] [data-device-posture]').text()).toContain('CUA: Lease')
    expect(wrapper.get('[data-device-id="d-ask"] [data-device-posture]').text()).toContain('CUA: Ask')
    expect(wrapper.get('[data-device-id="d-off"] [data-device-posture]').text()).not.toContain('CUA:')
    expect(wrapper.get('[data-device-id="d-omitted"] [data-device-posture]').text()).not.toContain('CUA:')
  })

  it('renders workspace posture badge, advertised root chips, and CLI setup help without raw paths', async () => {
    const { wrapper } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd-ws',
              name: 'WSL Workstation',
              slug: 'wsl-workstation',
              tokenPrefix: 'msn_ws123456',
              os: 'Linux 6.6',
              arch: 'X64',
              clientVersion: '0.5.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'AllowInRoots',
              shellPosture: 'Allow',
              workspacePosture: 'DevToolchain',
              allowGitWorktrees: true,
              workspaceRoots: [
                { alias: 'meshstead', isGitRepo: true, displayLeaf: 'meshstead' },
                { alias: 'scratch', isGitRepo: false, displayLeaf: 'scratch' },
              ],
              allowedRootCount: 2,
              connectedAt: '2026-12-12T12:00:00Z',
            },
          ],
        },
      },
    })

    const roots = wrapper.get('[data-device-id="d-ws"] [data-device-workspace-roots]')
    expect(roots.get('[data-device-workspace-posture]').text()).toBe('DevToolchain')
    expect(roots.get('[data-device-root-chip="meshstead"]').text()).toContain('meshstead')
    expect(roots.get('[data-device-root-chip="meshstead"]').text()).toContain('git')
    expect(roots.get('[data-device-root-chip="scratch"]').text()).toContain('scratch')
    expect(roots.get('[data-device-root-chip="scratch"]').text()).not.toContain('git')
    expect(wrapper.get('[data-workspace-roots-help]').text()).toContain('meshstead-node policy add-root myrepo ~/src/myrepo')
    expect(wrapper.get('[data-workspace-roots-help]').text()).toContain('meshstead-node agent add claude-code --root myrepo')
  })

  it('renders advertised ACP agent chips without raw host paths', async () => {
    const { wrapper } = await mountDevices({
      'GET /api/me/devices': {
        status: 200,
        body: {
          allowPersonalDevices: true,
          devices: [
            {
              id: 'd-acp',
              name: 'WSL Workstation',
              slug: 'wsl-workstation',
              tokenPrefix: 'msn_acp12345',
              os: 'Linux 6.6',
              arch: 'X64',
              clientVersion: '0.6.0',
              createdAt: '2026-12-12T10:00:00Z',
              lastSeenAt: '2026-12-12T12:00:00Z',
              online: true,
              inGraceWindow: false,
              filesPosture: 'AllowInRoots',
              shellPosture: 'Allow',
              workspacePosture: 'DevToolchain',
              workspaceRoots: [{ alias: 'myrepo', isGitRepo: true, displayLeaf: 'myrepo' }],
              acpAgents: [
                { slug: 'claude-code', preset: 'claude-code', displayName: 'Claude Code', agentId: 'acp-claude', defaultRootAlias: 'myrepo' },
                { slug: 'hermes', preset: 'hermes', displayName: 'Hermes', agentId: 'acp-hermes', defaultRootAlias: null },
              ],
              allowedRootCount: 1,
              connectedAt: '2026-12-12T12:00:00Z',
            },
          ],
        },
      },
    })

    const acp = wrapper.get('[data-device-id="d-acp"] [data-device-acp-agents]')
    expect(acp.get('[data-device-acp-agent-chip="claude-code"]').text()).toContain('Claude Code')
    expect(acp.get('[data-device-acp-agent-chip="claude-code"]').text()).toContain('@acp-claude')
    expect(acp.get('[data-device-acp-agent-chip="claude-code"]').text()).toContain('root: myrepo')
    expect(acp.get('[data-device-acp-agent-chip="hermes"]').text()).toContain('Hermes')
    expect(acp.get('[data-device-acp-agent-chip="hermes"]').text()).toContain('@acp-hermes')
    expect(acp.get('[data-device-acp-agent-chip="hermes"]').text()).not.toContain('root:')
  })
})
