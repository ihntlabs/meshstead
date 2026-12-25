import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import WorkspaceSwitcherPill from '@/features/chat/components/WorkspaceSwitcherPill.vue'
import type { RoomWorkspaceBindingView } from '@/features/chat/types'
import { flush, queryPlugin, stubApi, testQueryClient, type Route } from './helpers'

function makeRouter() {
  return createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }],
  })
}

function makeBinding(overrides: Partial<RoomWorkspaceBindingView> = {}): RoomWorkspaceBindingView {
  return {
    workspaceKey: 'p-p1-a1',
    targetKind: 'managed_sandbox',
    deviceId: null,
    deviceName: null,
    deviceOnline: false,
    devicePaused: false,
    devicePosture: null,
    rootAlias: null,
    displayLeaf: null,
    worktreeBranch: null,
    gitCheckpointMode: 'off',
    allowPersonalDevices: true,
    allowDirectNodeWorkspaces: true,
    eligibleDevices: [
      {
        id: 'd1',
        name: 'WSL Rig',
        online: true,
        paused: false,
        workspacePosture: 'DevToolchain',
        allowGitWorktrees: true,
        roots: [
          { alias: 'meshstead', isGitRepo: true, displayLeaf: 'meshstead' },
          { alias: 'notes', isGitRepo: false, displayLeaf: 'notes' },
        ],
      },
    ],
    ...overrides,
  }
}

let mounted: VueWrapper | null = null

function stubDesktopMedia(matches: boolean) {
  vi.stubGlobal(
    'matchMedia',
    vi.fn((query: string) => ({
      matches,
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    })),
  )
}

async function mountPill(
  props: { roomId: string | null; isPrivateRoom: boolean },
  routes: Record<string, Route>,
  desktop = true,
) {
  stubDesktopMedia(desktop)
  const stub = stubApi(routes)
  const client = testQueryClient()
  const wrapper = mount(WorkspaceSwitcherPill, {
    props,
    global: {
      plugins: [makeRouter(), queryPlugin(client)],
      stubs: {
        Popover: { template: '<div><slot /></div>' },
        PopoverTrigger: { template: '<div><slot /></div>' },
        PopoverContent: { template: '<div data-popover-content><slot /></div>' },
        Sheet: { template: '<div><slot /></div>' },
        SheetContent: { template: '<div data-sheet-content><slot /></div>' },
        SheetHeader: { template: '<div><slot /></div>' },
        SheetTitle: { template: '<h3><slot /></h3>' },
        SheetDescription: { template: '<p><slot /></p>' },
      },
    },
  })
  mounted = wrapper
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, client, ...stub }
}

describe('WorkspaceSwitcherPill', () => {
  afterEach(() => {
    mounted?.unmount()
    mounted = null
    vi.unstubAllGlobals()
  })

  it('hides pill in shared rooms when sandbox-bound and user cannot manage or hosts are off', async () => {
    const { wrapper, calls } = await mountPill(
      { roomId: 'r-shared', isPrivateRoom: false },
      {
        'GET /api/rooms/r-shared/workspace-binding': {
          status: 200,
          body: makeBinding({
            workspaceKey: 's-r-shared',
            targetKind: 'managed_sandbox',
            isSharedRoom: true,
            canManageBinding: false,
            allowWorkspaceHosts: true,
          }),
        },
      },
    )
    expect(calls).toContain('GET /api/rooms/r-shared/workspace-binding')
    expect(wrapper.find('[data-workspace-switcher-pill]').exists()).toBe(false)
  })

  it('shows read-only Host Worktree pill for non-admin in shared room', async () => {
    const { wrapper } = await mountPill(
      { roomId: 'r-shared', isPrivateRoom: false },
      {
        'GET /api/rooms/r-shared/workspace-binding': {
          status: 200,
          body: makeBinding({
            workspaceKey: 's-r-shared',
            targetKind: 'node_worktree',
            deviceId: 'h1',
            deviceName: 'build-box-01',
            deviceOnline: true,
            devicePosture: 'DevToolchain',
            rootAlias: 'meshstead',
            worktreeBranch: 'agent/fix-tests',
            isSharedRoom: true,
            canManageBinding: false,
            allowWorkspaceHosts: true,
            eligibleDevices: [],
          }),
        },
      },
    )
    const pill = wrapper.get('[data-workspace-switcher-pill]')
    expect(pill.attributes('data-workspace-target')).toBe('node_worktree')
    expect(pill.text()).toContain('Host Worktree · build-box-01')

    expect(wrapper.find('[data-workspace-switcher-readonly]').exists()).toBe(true)
    expect(wrapper.get('[data-readonly-target-label]').text()).toBe('Host Worktree')
    expect(wrapper.get('[data-readonly-host-name]').text()).toBe('build-box-01')
    expect(wrapper.get('[data-readonly-root-alias]').text()).toBe('meshstead')
    expect(wrapper.get('[data-readonly-worktree-branch]').text()).toBe('agent/fix-tests')
    expect(wrapper.get('[data-readonly-admin-note]').text()).toContain('managed by an organization admin')
    expect(wrapper.find('[data-apply-workspace-binding]').exists()).toBe(false)
  })

  it('shows amber read-only Host Direct pill for non-admin in shared room even when hosts disabled', async () => {
    const { wrapper } = await mountPill(
      { roomId: 'r-shared', isPrivateRoom: false },
      {
        'GET /api/rooms/r-shared/workspace-binding': {
          status: 200,
          body: makeBinding({
            workspaceKey: 's-r-shared',
            targetKind: 'node_direct',
            deviceId: 'h2',
            deviceName: 'wsl-dev',
            deviceOnline: false,
            devicePaused: true,
            devicePosture: 'Unconfined',
            rootAlias: 'api',
            isSharedRoom: true,
            canManageBinding: false,
            allowWorkspaceHosts: false,
            eligibleDevices: [],
          }),
        },
      },
      false,
    )
    const pill = wrapper.get('[data-workspace-switcher-pill]')
    expect(pill.attributes('data-workspace-target')).toBe('node_direct')
    expect(pill.text()).toBe('Host Direct')
    expect(wrapper.find('[data-workspace-offline-dot]').exists()).toBe(true)
    expect(wrapper.get('[data-readonly-host-status]').text()).toBe('Paused')
    expect(wrapper.get('[data-readonly-direct-warning]').text()).toContain('shared folder')
  })

  it('allows org admin to switch shared room to Host Git Worktree', async () => {
    const sharedHost = {
      id: 'h1',
      name: 'build-box-01',
      online: true,
      paused: false,
      workspacePosture: 'DevToolchain' as const,
      allowGitWorktrees: true,
      roots: [{ alias: 'meshstead', isGitRepo: true, displayLeaf: 'meshstead' }],
    }
    const { wrapper, fetchMock } = await mountPill(
      { roomId: 'r-shared', isPrivateRoom: false },
      {
        'GET /api/rooms/r-shared/workspace-binding': {
          status: 200,
          body: makeBinding({
            workspaceKey: 's-r-shared',
            targetKind: 'managed_sandbox',
            isSharedRoom: true,
            canManageBinding: true,
            allowWorkspaceHosts: true,
            eligibleDevices: [sharedHost],
          }),
        },
        'PUT /api/rooms/r-shared/workspace-binding': {
          status: 200,
          body: makeBinding({
            workspaceKey: 's-r-shared',
            targetKind: 'node_worktree',
            deviceId: 'h1',
            deviceName: 'build-box-01',
            deviceOnline: true,
            rootAlias: 'meshstead',
            isSharedRoom: true,
            canManageBinding: true,
            allowWorkspaceHosts: true,
            eligibleDevices: [sharedHost],
          }),
        },
      },
    )

    expect(wrapper.text()).toContain('Host Git Worktree')
    expect(wrapper.text()).toContain('Host Direct Folder')
    await wrapper.get('[data-target-option="node_worktree"]').trigger('click')
    await flush()
    await wrapper.get('[data-apply-workspace-binding]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(
      ([url, init]) => String(url).includes('/api/rooms/r-shared/workspace-binding') && init?.method === 'PUT',
    )
    expect(put).toBeDefined()
    expect(wrapper.get('[data-workspace-switcher-pill]').text()).toContain('Host Worktree · build-box-01')
  })

  it('hides pill when org disables personal devices', async () => {
    const { wrapper } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': {
          status: 200,
          body: makeBinding({ allowPersonalDevices: false }),
        },
      },
    )
    expect(wrapper.find('[data-workspace-switcher-pill]').exists()).toBe(false)
  })

  it('renders neutral Sandbox pill and switches to WSL Git Worktree with git_stash checkpoint', async () => {
    const updated = makeBinding({
      targetKind: 'node_worktree',
      deviceId: 'd1',
      deviceName: 'WSL Rig',
      deviceOnline: true,
      devicePosture: 'DevToolchain',
      rootAlias: 'meshstead',
      displayLeaf: 'meshstead',
      gitCheckpointMode: 'git_stash',
    })
    const { wrapper, fetchMock } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': { status: 200, body: makeBinding() },
        'PUT /api/rooms/r1/workspace-binding': { status: 200, body: updated },
      },
    )

    const pill = wrapper.get('[data-workspace-switcher-pill]')
    expect(pill.attributes('data-workspace-target')).toBe('managed_sandbox')
    expect(pill.text()).toContain('Sandbox')

    await wrapper.get('[data-target-option="node_worktree"]').trigger('click')
    await flush()
    await wrapper.get('[data-workspace-git-stash]').trigger('click')
    await flush()
    await wrapper.get('[data-apply-workspace-binding]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(
      ([url, init]) => String(url).includes('/api/rooms/r1/workspace-binding') && init?.method === 'PUT',
    )
    expect(put).toBeDefined()
    expect(JSON.parse(String(put![1]!.body))).toEqual({
      targetKind: 'node_worktree',
      deviceId: 'd1',
      rootAlias: 'meshstead',
      gitCheckpointMode: 'git_stash',
    })
    expect(wrapper.get('[data-workspace-switcher-pill]').attributes('data-workspace-target')).toBe('node_worktree')
    expect(wrapper.get('[data-workspace-switcher-pill]').text()).toContain('WSL Worktree · WSL Rig')
  })

  it('shows offline dot when bound worktree device is offline or paused', async () => {
    const { wrapper } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': {
          status: 200,
          body: makeBinding({
            targetKind: 'node_worktree',
            deviceId: 'd1',
            deviceName: 'WSL Rig',
            deviceOnline: false,
            rootAlias: 'meshstead',
          }),
        },
      },
    )
    expect(wrapper.find('[data-workspace-offline-dot]').exists()).toBe(true)
    expect(wrapper.get('[data-workspace-switcher-pill]').text()).toContain('WSL Worktree · WSL Rig')
  })

  it('renders amber WSL Direct pill with one-tap Switch to Managed Sandbox button', async () => {
    const { wrapper, fetchMock } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': {
          status: 200,
          body: makeBinding({
            targetKind: 'node_direct',
            deviceId: 'd1',
            deviceName: 'WSL Rig',
            deviceOnline: true,
            devicePosture: 'DevToolchain',
            rootAlias: 'notes',
            displayLeaf: 'notes',
          }),
        },
        'PUT /api/rooms/r1/workspace-binding': {
          status: 200,
          body: makeBinding({ targetKind: 'managed_sandbox' }),
        },
      },
    )

    const pill = wrapper.get('[data-workspace-switcher-pill]')
    expect(pill.attributes('data-workspace-target')).toBe('node_direct')
    expect(pill.text()).toContain('WSL Direct · WSL Rig')
    expect(wrapper.get('[data-direct-warning]').text()).toContain('your folder')

    await wrapper.get('[data-switch-managed-sandbox]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(
      ([url, init]) => String(url).includes('/api/rooms/r1/workspace-binding') && init?.method === 'PUT',
    )
    expect(put).toBeDefined()
    expect(JSON.parse(String(put![1]!.body))).toEqual({ targetKind: 'managed_sandbox' })
    expect(wrapper.get('[data-workspace-switcher-pill]').attributes('data-workspace-target')).toBe('managed_sandbox')
  })

  it('disables WSL Direct option when allowDirectNodeWorkspaces is false', async () => {
    const { wrapper } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': {
          status: 200,
          body: makeBinding({ allowDirectNodeWorkspaces: false }),
        },
      },
    )
    const directRadio = wrapper.get('[data-target-option="node_direct"]')
    expect(directRadio.attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('Disabled by your organization admin.')
  })

  it('shows copyable add-root hint and devices link when no device advertises roots', async () => {
    const { wrapper } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': {
          status: 200,
          body: makeBinding({
            eligibleDevices: [
              {
                id: 'd1',
                name: 'WSL Rig',
                online: true,
                paused: false,
                workspacePosture: 'Scrubbed',
                allowGitWorktrees: true,
                roots: [],
              },
            ],
          }),
        },
      },
    )

    const hint = wrapper.get('[data-no-roots-hint]')
    expect(hint.text()).toContain('meshstead-node policy add-root myrepo ~/src/myrepo')
    expect(hint.get('a').attributes('href')).toBe('/settings/devices')
    expect(wrapper.get('[data-target-option="node_worktree"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-target-option="node_direct"]').attributes('disabled')).toBeDefined()
  })

  it('renders compact mobile sheet trigger on narrow viewports', async () => {
    const { wrapper } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': {
          status: 200,
          body: makeBinding({
            targetKind: 'node_worktree',
            deviceId: 'd1',
            deviceName: 'WSL Rig',
            deviceOnline: true,
            rootAlias: 'meshstead',
          }),
        },
      },
      false,
    )
    const pill = wrapper.get('[data-workspace-switcher-pill]')
    expect(pill.text()).toBe('Worktree')
    expect(pill.attributes('aria-label')).toBe('Workspace: WSL Worktree · WSL Rig')
    expect(wrapper.find('[data-sheet-content]').exists()).toBe(true)
  })

  it('syncs root alias when switching between devices with distinct roots', async () => {
    const multiDevice = makeBinding({
      targetKind: 'node_worktree',
      deviceId: 'd1',
      deviceName: 'Rig One',
      deviceOnline: true,
      rootAlias: 'repo-a',
      displayLeaf: 'repo-a',
      eligibleDevices: [
        {
          id: 'd1',
          name: 'Rig One',
          online: true,
          paused: false,
          workspacePosture: 'DevToolchain',
          allowGitWorktrees: true,
          roots: [{ alias: 'repo-a', isGitRepo: true, displayLeaf: 'repo-a' }],
        },
        {
          id: 'd2',
          name: 'Rig Two',
          online: true,
          paused: false,
          workspacePosture: 'DevToolchain',
          allowGitWorktrees: true,
          roots: [
            { alias: 'repo-b', isGitRepo: true, displayLeaf: 'repo-b' },
            { alias: 'repo-c', isGitRepo: true, displayLeaf: 'repo-c' },
          ],
        },
      ],
    })
    const { wrapper, fetchMock } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': { status: 200, body: multiDevice },
        'PUT /api/rooms/r1/workspace-binding': {
          status: 200,
          body: { ...multiDevice, deviceId: 'd2', deviceName: 'Rig Two', rootAlias: 'repo-b', displayLeaf: 'repo-b' },
        },
      },
    )

    const selects = wrapper.findAllComponents({ name: 'Select' })
    expect(selects.length).toBeGreaterThanOrEqual(1)
    selects[0]!.vm.$emit('update:modelValue', 'd2')
    for (let i = 0; i < 4; i++) await flush()

    const updatedSelects = wrapper.findAllComponents({ name: 'Select' })
    expect(updatedSelects.length).toBe(2)
    expect(updatedSelects[1]!.props('modelValue')).toBe('repo-b')

    await wrapper.get('[data-apply-workspace-binding]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(
      ([url, init]) => String(url).includes('/api/rooms/r1/workspace-binding') && init?.method === 'PUT',
    )
    expect(put).toBeDefined()
    expect(JSON.parse(String(put![1]!.body))).toEqual({
      targetKind: 'node_worktree',
      deviceId: 'd2',
      rootAlias: 'repo-b',
      gitCheckpointMode: 'off',
    })
  })

  it('shows SSH · <targetName> pill, switches to ssh_host, and renders read-only SSH summary in shared rooms', async () => {
    const sshTarget = {
      id: 'ssh-1',
      name: 'build-box',
      host: 'build-box.lan',
      port: 22,
      username: 'deploy',
      rootPath: '/srv/app',
      verified: true,
    }
    const base = makeBinding({
      workspaceKey: 's-r-ssh',
      targetKind: 'ssh_host',
      sshTargetId: 'ssh-1',
      sshTargetName: 'build-box',
      sshDisplayHost: 'deploy@build-box.lan:app',
      isSharedRoom: true,
      canManageBinding: false,
      allowSshWorkspaces: true,
      allowWorkspaceHosts: false,
      eligibleDevices: [],
      eligibleSshTargets: [sshTarget],
    })
    const ro = await mountPill(
      { roomId: 'r-ssh', isPrivateRoom: false },
      { 'GET /api/rooms/r-ssh/workspace-binding': { status: 200, body: base } },
    )
    const pill = ro.wrapper.get('[data-workspace-switcher-pill]')
    expect(pill.attributes('data-workspace-target')).toBe('ssh_host')
    expect(pill.text()).toContain('SSH · build-box')
    expect(ro.wrapper.get('[data-readonly-target-label]').text()).toBe('SSH Remote Host')
    expect(ro.wrapper.get('[data-readonly-ssh-name]').text()).toBe('build-box')
    expect(ro.wrapper.get('[data-readonly-ssh-host]').text()).toBe('deploy@build-box.lan:app')
    ro.wrapper.unmount()

    const manageable = makeBinding({
      workspaceKey: 'p-p1-a1',
      targetKind: 'managed_sandbox',
      allowPersonalDevices: false,
      allowSshWorkspaces: true,
      allowPersonalSshWorkspaces: true,
      eligibleDevices: [],
      eligibleSshTargets: [sshTarget],
    })
    const rw = await mountPill(
      { roomId: 'r-priv', isPrivateRoom: true },
      {
        'GET /api/rooms/r-priv/workspace-binding': { status: 200, body: manageable },
        'PUT /api/rooms/r-priv/workspace-binding': {
          status: 200,
          body: { ...manageable, targetKind: 'ssh_host', sshTargetId: 'ssh-1', sshTargetName: 'build-box' },
        },
      },
    )
    await rw.wrapper.get('[data-target-option="ssh_host"]').trigger('click')
    await flush()
    expect(rw.wrapper.find('[data-ssh-picker-section]').exists()).toBe(true)
    await rw.wrapper.get('[data-apply-workspace-binding]').trigger('click')
    await flush()
    const put = rw.fetchMock.mock.calls.find(
      ([url, init]) => String(url).includes('/api/rooms/r-priv/workspace-binding') && init?.method === 'PUT',
    )
    expect(put).toBeDefined()
    expect(JSON.parse(String(put![1]!.body))).toEqual({
      targetKind: 'ssh_host',
      sshTargetId: 'ssh-1',
    })
  })

  it('orders targets Sandbox -> Local Git Clone -> Worktree -> Direct -> SSH and switches to node_clone', async () => {
    const sshTarget = {
      id: 'ssh-1',
      name: 'build-box',
      host: 'build-box.lan',
      port: 22,
      username: 'deploy',
      rootPath: '/srv/app',
      verified: true,
    }
    const base = makeBinding({
      allowSshWorkspaces: true,
      allowPersonalSshWorkspaces: true,
      eligibleSshTargets: [sshTarget],
    })
    const cloned = makeBinding({
      targetKind: 'node_clone',
      deviceId: 'd1',
      deviceName: 'WSL Rig',
      deviceOnline: true,
      rootAlias: 'meshstead',
      displayLeaf: 'meshstead',
      cloneBranch: 'meshstead/p-p1-a1',
      cloneFetchCommand: 'git fetch ~/.local/share/meshstead-node/clones/meshstead-p-p1-a1 meshstead/p-p1-a1',
    })

    const { wrapper, fetchMock } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': { status: 200, body: base },
        'PUT /api/rooms/r1/workspace-binding': { status: 200, body: cloned },
      },
    )

    const optionOrder = wrapper.findAll('[data-target-option]').map((el) => el.attributes('data-target-option'))
    expect(optionOrder).toEqual(['managed_sandbox', 'node_clone', 'node_worktree', 'node_direct', 'ssh_host'])
    expect(wrapper.text()).toContain('Local Git Clone')
    expect(wrapper.text()).toContain('separate clone')

    await wrapper.get('[data-target-option="node_clone"]').trigger('click')
    await flush()
    await wrapper.get('[data-apply-workspace-binding]').trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(
      ([url, init]) => String(url).includes('/api/rooms/r1/workspace-binding') && init?.method === 'PUT',
    )
    expect(put).toBeDefined()
    expect(JSON.parse(String(put![1]!.body))).toEqual({
      targetKind: 'node_clone',
      deviceId: 'd1',
      rootAlias: 'meshstead',
      gitCheckpointMode: 'off',
    })

    const pill = wrapper.get('[data-workspace-switcher-pill]')
    expect(pill.attributes('data-workspace-target')).toBe('node_clone')
    expect(pill.text()).toContain('Clone · meshstead')
    expect(pill.classes()).toEqual(expect.arrayContaining(['border-primary/30', 'bg-primary/10', 'text-primary']))
  })

  it('disables node_worktree and node_direct when device reports cloneOnly: true', async () => {
    const { wrapper } = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      {
        'GET /api/rooms/r1/workspace-binding': {
          status: 200,
          body: makeBinding({
            eligibleDevices: [
              {
                id: 'd1',
                name: 'Clone Box',
                online: true,
                paused: false,
                workspacePosture: 'DevToolchain',
                allowGitWorktrees: true,
                allowGitClones: true,
                cloneOnly: true,
                roots: [{ alias: 'meshstead', isGitRepo: true, displayLeaf: 'meshstead' }],
              },
            ],
          }),
        },
      },
    )

    expect(wrapper.get('[data-target-option="node_clone"]').attributes('disabled')).toBeUndefined()
    expect(wrapper.get('[data-target-option="node_worktree"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[data-target-option="node_direct"]').attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('Only clone workspaces are enabled on this device')
  })

  it('renders mobile Clone label, deviceName fallback, and copyable git fetch snippet in editable and read-only views', async () => {
    const execCommand = vi.fn(() => true)
    Object.defineProperty(document, 'execCommand', { value: execCommand, configurable: true })

    const fetchCmd = 'git fetch ~/.local/share/meshstead-node/clones/meshstead-abc meshstead/abc'
    const cloneBinding = makeBinding({
      targetKind: 'node_clone',
      deviceId: 'd1',
      deviceName: 'WSL Rig',
      deviceOnline: true,
      rootAlias: 'meshstead',
      cloneBranch: 'meshstead/abc',
      cloneFetchCommand: fetchCmd,
    })

    const rw = await mountPill(
      { roomId: 'r1', isPrivateRoom: true },
      { 'GET /api/rooms/r1/workspace-binding': { status: 200, body: cloneBinding } },
      false,
    )
    expect(rw.wrapper.get('[data-workspace-switcher-pill]').text()).toBe('Clone')
    expect(rw.wrapper.get('[data-clone-branch]').text()).toBe('meshstead/abc')
    const rwInput = rw.wrapper.get('[data-clone-fetch-command]')
    expect(rwInput.attributes('autocorrect')).toBe('off')
    expect(rwInput.attributes('autocapitalize')).toBe('off')
    expect(rwInput.attributes('spellcheck')).toBe('false')
    const rwCopy = rw.wrapper.get('[data-copy-clone-fetch]')
    expect(rwCopy.classes()).toContain('pointer-coarse:min-h-11')
    await rwCopy.trigger('click')
    await flush()
    expect(execCommand).toHaveBeenCalledWith('copy')
    rw.wrapper.unmount()

    const ro = await mountPill(
      { roomId: 'r-shared', isPrivateRoom: false },
      {
        'GET /api/rooms/r-shared/workspace-binding': {
          status: 200,
          body: makeBinding({
            ...cloneBinding,
            rootAlias: null,
            isSharedRoom: true,
            canManageBinding: false,
            allowWorkspaceHosts: true,
            eligibleDevices: [],
          }),
        },
      },
      true,
    )
    expect(ro.wrapper.get('[data-workspace-switcher-pill]').text()).toContain('Clone · WSL Rig')
    expect(ro.wrapper.get('[data-readonly-target-label]').text()).toBe('Local Git Clone')
    expect(ro.wrapper.get('[data-clone-branch]').text()).toBe('meshstead/abc')
    expect(ro.wrapper.get('[data-clone-fetch-command]').element).toHaveProperty('value', fetchCmd)
  })
})
