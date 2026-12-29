import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it } from 'vitest'
import { defineComponent, h, provide } from 'vue'
import ExtensionPackInstallDialog from '@/features/admin/components/ExtensionPackInstallDialog.vue'
import McpServerCard from '@/features/admin/components/McpServerCard.vue'
import McpServerFormDialog from '@/features/admin/components/McpServerFormDialog.vue'
import { integrationsKey, makeEnvRow, useIntegrations } from '@/features/admin/composables/useIntegrations'
import type { ExtensionPackPreviewView } from '@/features/admin/extensionPacksApi'
import type { McpServerView } from '@/features/admin/integrationsApi'
import SkillImportDialog from '@/features/settings/components/SkillImportDialog.vue'
import CapabilityDisclosurePanel from '@/shared/components/CapabilityDisclosurePanel.vue'
import type { CapabilityDisclosureView, SkillVettingView, VettingReportView } from '@/shared/types/vetting'
import { chooseOption, flush, queryPlugin, stubApi, stubApiDeferred, testQueryClient } from './helpers'

const mounted: VueWrapper[] = []

function makeDisclosure(overrides: Partial<CapabilityDisclosureView> = {}): CapabilityDisclosureView {
  return {
    riskLevel: 'Low',
    hasStdioCommands: false,
    hasExecutableFiles: false,
    hasCriticalFindings: false,
    hasHiddenUnicode: false,
    networkHosts: [],
    requiredSecretKeys: [],
    executablePaths: [],
    mcpAppUiResources: [],
    mcpServers: [],
    skills: [],
    findings: [],
    warnings: [],
    ...overrides,
  }
}

function makeReport(overrides: Partial<VettingReportView> = {}): VettingReportView {
  return {
    disclosure: makeDisclosure(),
    overallStatus: 'Passed',
    dryRunExecuted: true,
    canaryLeaked: false,
    executableProbes: [],
    mcpProbes: [],
    combinedFindings: [],
    summary: 'Sandbox check finished cleanly.',
    elapsedMs: 142,
    ...overrides,
  }
}

function setCheckbox(el: Element | null, checked: boolean) {
  expect(el).not.toBeNull()
  const btn = el as HTMLButtonElement
  if ((btn.getAttribute('aria-checked') === 'true') !== checked) {
    btn.click()
  }
}

afterEach(() => {
  while (mounted.length) mounted.pop()!.unmount()
  document.body.innerHTML = ''
})

describe('CapabilityDisclosurePanel', () => {
  it('renders clean Low risk disclosure without finding filler or dry-run strip', () => {
    const wrapper = mount(CapabilityDisclosurePanel, {
      props: {
        disclosure: makeDisclosure({ riskLevel: 'Low' }),
      },
    })
    mounted.push(wrapper)

    expect(wrapper.get('[data-disclosure-risk]').text()).toBe('Low risk')
    expect(wrapper.find('[data-disclosure-finding-count]').exists()).toBe(false)
    expect(wrapper.find('[data-disclosure-findings]').exists()).toBe(false)
    expect(wrapper.find('[data-dry-run-section]').exists()).toBe(false)
    expect(wrapper.find('[data-critical-gate]').exists()).toBe(false)
  })

  it('orders findings Critical -> Warning -> Info and expands capability details', () => {
    const disclosure = makeDisclosure({
      riskLevel: 'Critical',
      hasStdioCommands: true,
      hasExecutableFiles: true,
      hasCriticalFindings: true,
      hasHiddenUnicode: true,
      networkHosts: ['api.example.com'],
      requiredSecretKeys: ['GITHUB_TOKEN'],
      executablePaths: ['scripts/run.py'],
      mcpAppUiResources: ['ui://demo/widget'],
      mcpServers: [
        {
          slug: 'demo',
          name: 'Demo',
          transport: 'stdio',
          command: 'npx',
          args: ['-y', '@demo/mcp'],
          url: null,
          authKind: 'none',
          authHeaderName: null,
          networkHosts: [],
          secretEnvKeys: ['GITHUB_TOKEN'],
          plainEnv: [{ key: 'LOG_LEVEL', value: 'info', isSecret: false, isSuspicious: false }],
          requiresAuthSecret: false,
          discoveredTools: [],
          findings: [],
        },
      ],
      skills: [
        {
          name: 'demo-skill',
          description: 'Runs script',
          fileCount: 2,
          executableCount: 1,
          executables: [
            {
              path: 'scripts/run.py',
              runtime: 'python3',
              readsEnvironment: true,
              usesNetwork: true,
              spawnsSubprocess: false,
              touchesOutsideWorkspace: false,
              findings: [],
            },
          ],
          findings: [],
        },
      ],
      findings: [
        { severity: 'Info', kind: 'McpAppUiResource', target: 'ui://demo/widget', detail: 'Registers MCP App iframe.' },
        { severity: 'Critical', kind: 'HiddenUnicodeInSkill', target: 'SKILL.md', detail: 'Hidden Plane-14 tag runes detected.' },
        { severity: 'Warning', kind: 'ReadsEnvironment', target: 'scripts/run.py', detail: 'Reads process environment.' },
      ],
    })

    const wrapper = mount(CapabilityDisclosurePanel, {
      props: { disclosure },
    })
    mounted.push(wrapper)

    expect(wrapper.get('[data-disclosure-risk]').text()).toBe('Critical')
    expect(wrapper.get('[data-disclosure-finding-count]').text()).toBe('3 findings')
    const severities = wrapper.findAll('[data-finding-severity]').map((el) => el.attributes('data-finding-severity'))
    expect(severities).toEqual(['Critical', 'Warning', 'Info'])
    expect(wrapper.text()).toContain('npx -y @demo/mcp')
    expect(wrapper.text()).toContain('scripts/run.py')
    expect(wrapper.text()).toContain('api.example.com')
    expect(wrapper.text()).toContain('GITHUB_TOKEN')
    expect(wrapper.text()).toContain('ui://demo/widget')
    expect(wrapper.find('[data-critical-gate]').exists()).toBe(true)
  })

  it('renders completed dry-run status, discovered MCP tools, and collapsed trace', () => {
    const report = makeReport({
      disclosure: makeDisclosure({ hasStdioCommands: true, riskLevel: 'Medium' }),
      overallStatus: 'NeedsNetworkInstall',
      mcpProbes: [
        {
          slug: 'demo',
          command: 'npx -y @demo/mcp',
          handshakeOk: true,
          timedOut: false,
          networkBlocked: true,
          canaryLeaked: false,
          status: 'NeedsNetworkInstall',
          discoveredTools: [
            {
              remoteName: 'list_items',
              toolName: 'mcp_demo_list_items',
              readOnlyHint: true,
              destructiveHint: false,
              uiResourceUri: 'ui://demo/list',
              modelVisible: true,
              appVisible: true,
              cspDomains: [],
            },
            {
              remoteName: 'delete_item',
              toolName: 'mcp_demo_delete_item',
              readOnlyHint: false,
              destructiveHint: true,
              uiResourceUri: null,
              modelVisible: true,
              appVisible: false,
              cspDomains: [],
            },
          ],
          trace: 'ECONNREFUSED registry.npmjs.org',
        },
      ],
    })

    const wrapper = mount(CapabilityDisclosurePanel, {
      props: { report, dryRunState: 'completed' },
    })
    mounted.push(wrapper)

    expect(wrapper.get('[data-dry-run-status]').text()).toBe('Offline package — egress blocked')
    const toolsText = wrapper.get('[data-dry-run-tools]').text()
    expect(toolsText).toContain('mcp_demo_list_items')
    expect(toolsText).toContain('Read-only')
    expect(toolsText).toContain('MCP App')
    expect(toolsText).toContain('mcp_demo_delete_item')
    expect(toolsText).toContain('Destructive')
    const trace = wrapper.get('[data-dry-run-trace]')
    expect(trace.attributes('open')).toBeUndefined()
    expect(trace.text()).toContain('ECONNREFUSED registry.npmjs.org')
  })

  it('renders running and stale dry-run states accurately', () => {
    const running = mount(CapabilityDisclosurePanel, {
      props: { disclosure: makeDisclosure({ hasStdioCommands: true }), dryRunState: 'running' },
    })
    mounted.push(running)
    expect(running.find('[data-dry-run-loading]').exists()).toBe(true)

    const stale = mount(CapabilityDisclosurePanel, {
      props: { disclosure: makeDisclosure({ hasStdioCommands: true }), dryRunState: 'stale' },
    })
    mounted.push(stale)
    expect(stale.get('[data-dry-run-stale]').text()).toContain('Configuration changed — re-run dry-run')
  })
})

describe('ExtensionPackInstallDialog vetting & secret exclusion', () => {
  it('runs dry-run without sending real secrets and gates install on critical findings', async () => {
    const preview: ExtensionPackPreviewView = {
      slug: 'acme-stdio',
      name: 'Acme Stdio',
      version: '1.0.0',
      description: 'Test pack with secret env and stdio server',
      author: 'Acme',
      homepage: null,
      category: 'Developer',
      sourceKind: 'curated',
      packAlreadyInstalled: false,
      mcpServers: [
        {
          slug: 'acme',
          name: 'Acme',
          transport: 'stdio',
          url: null,
          command: 'npx',
          args: ['-y', '@acme/mcp'],
          authKind: 'none',
          authHeaderName: null,
          secretEnvKeys: ['ACME_TOKEN'],
          requiresAuthSecret: true,
          plainEnv: [{ key: 'MODE', value: 'prod', isSecret: false }],
          alreadyExists: false,
        },
      ],
      skills: [],
      capabilities: {
        hasStdioCommands: true,
        hasSkillScripts: false,
        networkHosts: ['api.acme.example'],
        requiredSecretKeys: ['ACME_TOKEN'],
        scriptPaths: [],
        riskLevel: 'Medium',
      },
      warnings: [],
      disclosure: makeDisclosure({
        riskLevel: 'Medium',
        hasStdioCommands: true,
        networkHosts: ['api.acme.example'],
        requiredSecretKeys: ['ACME_TOKEN'],
      }),
    }

    const canaryReport = makeReport({
      disclosure: makeDisclosure({
        riskLevel: 'Critical',
        hasStdioCommands: true,
        hasCriticalFindings: true,
        requiredSecretKeys: ['ACME_TOKEN'],
      }),
      overallStatus: 'Critical',
      canaryLeaked: true,
      combinedFindings: [
        {
          severity: 'Critical',
          kind: 'CanarySecretExfiltration',
          target: 'stdio: acme',
          detail: 'Decoy secret appeared in stderr.',
        },
      ],
    })

    const stub = stubApi({
      'POST /api/admin/extension-packs/vet': { status: 200, body: canaryReport },
    })

    const wrapper = mount(ExtensionPackInstallDialog, {
      props: {
        open: true,
        sourceMode: 'catalog',
        selectedFile: null,
        manifestJson: '',
        catalog: [],
        catalogPending: false,
        preview: null,
        previewing: false,
        installing: false,
        error: null,
      },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)

    await wrapper.setProps({ preview })
    await flush()

    // Type real secret values — these must NEVER leave the browser during /vet!
    const authInput = document.body.querySelector('[data-ext-secret="acme"]') as HTMLInputElement
    const envInput = document.body.querySelector('[data-ext-env-secret="acme:ACME_TOKEN"]') as HTMLInputElement
    authInput.value = 'super-real-auth-secret'
    authInput.dispatchEvent(new Event('input'))
    envInput.value = 'super-real-env-secret'
    envInput.dispatchEvent(new Event('input'))
    await flush()

    const dryRunBtn = document.body.querySelector('[data-run-dry-run]') as HTMLButtonElement
    dryRunBtn.click()
    await flush()

    const vetCall = stub.fetchMock.mock.calls.find(([u]) => String(u).includes('/api/admin/extension-packs/vet'))
    expect(vetCall).toBeTruthy()
    const sentBody = String(vetCall![1]?.body ?? '')
    expect(sentBody).not.toContain('super-real-auth-secret')
    expect(sentBody).not.toContain('super-real-env-secret')
    expect(sentBody).not.toContain('serverSecrets')
    expect(sentBody).not.toContain('serverEnvSecrets')

    const installBtn = document.body.querySelector('[data-ext-confirm-install]') as HTMLButtonElement
    expect(document.body.querySelector('[data-dry-run-status]')?.textContent).toBe('Critical: Canary leak')
    expect(installBtn.disabled).toBe(true)

    setCheckbox(document.body.querySelector('[data-critical-ack]'), true)
    await flush()
    expect(installBtn.disabled).toBe(false)

    // Loading a new preview resets critical acknowledgement.
    await wrapper.setProps({ preview: { ...preview, version: '1.0.1', disclosure: { ...preview.disclosure!, riskLevel: 'Critical', hasCriticalFindings: true } } })
    await flush()
    expect(installBtn.disabled).toBe(true)
  })
})

describe('McpServerFormDialog dirty-state & zero-secret vetting', () => {
  it('excludes secrets from /api/admin/mcp/vet, marks dry-run stale on config edit, and gates critical save', async () => {
    setActivePinia(createPinia())
    const client = testQueryClient()
    let capturedBody: Record<string, unknown> | null = null

    const stub = stubApi({
      'GET /api/admin/plugins': { status: 200, body: [] },
      'GET /api/admin/mcp': { status: 200, body: [] },
      'POST /api/admin/mcp/vet': {
        status: 200,
        body: makeReport({
          disclosure: makeDisclosure({
            riskLevel: 'Critical',
            hasStdioCommands: true,
            hasCriticalFindings: true,
          }),
          overallStatus: 'Critical',
          canaryLeaked: true,
          combinedFindings: [
            {
              severity: 'Critical',
              kind: 'CanarySecretExfiltration',
              target: 'stdio: demo',
              detail: 'Canary leaked via stdout.',
            },
          ],
        }),
      },
    })
    const origImpl = stub.fetchMock.getMockImplementation()!
    stub.fetchMock.mockImplementation(async (input, init) => {
      if (String(input).includes('/api/admin/mcp/vet') && init?.body) {
        capturedBody = JSON.parse(String(init.body)) as Record<string, unknown>
      }
      return origImpl(input, init)
    })

    let apiRef!: ReturnType<typeof useIntegrations>
    const Host = defineComponent({
      setup() {
        apiRef = useIntegrations()
        provide(integrationsKey, apiRef)
        return () => h(McpServerFormDialog)
      },
    })

    const wrapper = mount(Host, {
      global: { plugins: [queryPlugin(client)] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()

    apiRef.openCreate()
    apiRef.setTransport('stdio')
    apiRef.form.name = 'Demo Stdio'
    apiRef.form.trust = 'untrusted'
    apiRef.form.command = 'python3'
    apiRef.form.argsText = 'server.py'
    apiRef.form.secret = 'top-secret-bearer'
    apiRef.form.envRows = [
      makeEnvRow({ key: 'API_KEY', value: 'real-api-key-value', isSecret: true, secretManual: true }),
      makeEnvRow({ key: 'LOG_LEVEL', value: 'debug', isSecret: false, secretManual: true }),
    ]
    await flush()

    const dryRunBtn = document.body.querySelector('[data-run-dry-run]') as HTMLButtonElement
    dryRunBtn.click()
    await flush()

    expect(capturedBody).not.toBeNull()
    expect(JSON.stringify(capturedBody)).not.toContain('top-secret-bearer')
    expect(JSON.stringify(capturedBody)).not.toContain('real-api-key-value')
    expect(capturedBody!['secretEnvKeys']).toEqual(['API_KEY'])
    expect(capturedBody!['plainEnv']).toEqual({ LOG_LEVEL: 'debug' })

    const saveBtn = document.body.querySelector('[data-mcp-save]') as HTMLButtonElement
    expect(saveBtn.disabled).toBe(true)

    setCheckbox(document.body.querySelector('[data-critical-ack]'), true)
    await flush()
    expect(saveBtn.disabled).toBe(false)

    // Editing a secret value must NOT mark dry-run stale.
    apiRef.form.envRows[0]!.value = 'rotated-secret-value'
    await flush()
    expect(document.body.querySelector('[data-dry-run-stale]')).toBeNull()

    // Editing command/args marks dry-run stale and resets critical ack, keeping the critical gate visible.
    apiRef.form.argsText = 'server.py --verbose'
    await flush()
    expect(document.body.querySelector('[data-dry-run-stale]')?.textContent).toContain('Configuration changed — re-run dry-run')
    expect(document.body.querySelector('[data-critical-gate]')).not.toBeNull()
    expect(saveBtn.disabled).toBe(true)
  })
})

describe('McpServerCard tool capability cues', () => {
  it('displays Read-only, Destructive, and MCP App cues cleanly on discovered tools', () => {
    const server: McpServerView = {
      slug: 'linear',
      name: 'Linear',
      transport: 'http',
      url: 'https://mcp.linear.app/mcp',
      enabled: true,
      trust: 'trusted',
      authKind: 'oauth',
      authHeaderName: null,
      hasSecret: false,
      command: null,
      args: [],
      envKeys: [],
      lastSyncedAt: '2026-12-18T12:00:00Z',
      lastSyncError: null,
      tools: [
        {
          remoteName: 'list_issues',
          toolName: 'mcp_linear_list_issues',
          description: 'List issues',
          effect: 'Read',
          enabled: true,
          readOnlyHint: true,
          destructiveHint: false,
          uiResourceUri: 'ui://linear/board',
        },
        {
          remoteName: 'delete_issue',
          toolName: 'mcp_linear_delete_issue',
          description: 'Delete issue',
          effect: 'Destructive',
          enabled: true,
          readOnlyHint: false,
          destructiveHint: true,
          uiResourceUri: null,
        },
      ],
    }

    const wrapper = mount(McpServerCard, {
      props: { server, busy: false, toolsExpanded: true },
      global: { stubs: { RouterLink: true } },
    })
    mounted.push(wrapper)

    const listRow = wrapper.get('[data-mcp-tool-row="linear:list_issues"]')
    expect(listRow.find('[data-mcp-tool-readonly]').exists()).toBe(true)
    expect(listRow.find('[data-mcp-tool-app]').exists()).toBe(true)
    expect(listRow.find('[data-mcp-tool-destructive]').exists()).toBe(false)

    const deleteRow = wrapper.get('[data-mcp-tool-row="linear:delete_issue"]')
    expect(deleteRow.find('[data-mcp-tool-destructive]').exists()).toBe(true)
    expect(deleteRow.find('[data-mcp-tool-readonly]').exists()).toBe(false)
    expect(deleteRow.find('[data-mcp-tool-app]').exists()).toBe(false)
  })
})

describe('SkillImportDialog vetting (.zip + .md + dry-run + critical gate)', () => {
  it('auto-vets .zip with dryRun=false, runs dryRun=true on demand, and gates critical import', async () => {
    setActivePinia(createPinia())
    const vetUrls: string[] = []

    const staticZipVet: SkillVettingView = {
      name: 'py-tool',
      description: 'Python helper skill',
      fileCount: 3,
      hasExecutables: true,
      executablePaths: ['scripts/run.py'],
      dropped: [],
      report: makeReport({
        dryRunExecuted: false,
        overallStatus: 'StaticOnly',
        disclosure: makeDisclosure({
          riskLevel: 'Medium',
          hasExecutableFiles: true,
          executablePaths: ['scripts/run.py'],
        }),
      }),
    }

    const dryRunZipVet: SkillVettingView = {
      ...staticZipVet,
      report: makeReport({
        dryRunExecuted: true,
        overallStatus: 'Critical',
        canaryLeaked: true,
        disclosure: makeDisclosure({
          riskLevel: 'Critical',
          hasExecutableFiles: true,
          hasCriticalFindings: true,
          executablePaths: ['scripts/run.py'],
        }),
        combinedFindings: [
          {
            severity: 'Critical',
            kind: 'CanarySecretExfiltration',
            target: 'scripts/run.py',
            detail: 'Script echoed decoy secret.',
          },
        ],
      }),
    }

    const stub = stubApi({
      'GET /api/rooms': { status: 200, body: [{ id: 'r1', name: 'General', agents: ['jules'], archivedAt: null }] },
      'POST /api/skills/shared/vet': { status: 200, body: staticZipVet },
    })
    const origImpl = stub.fetchMock.getMockImplementation()!
    stub.fetchMock.mockImplementation(async (input, init) => {
      const url = String(input)
      if (url.includes('/api/skills/shared/vet')) {
        vetUrls.push(url)
        const body = url.includes('dryRun=true') ? dryRunZipVet : staticZipVet
        return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return origImpl(input, init)
    })

    const wrapper = mount(SkillImportDialog, {
      props: {
        open: true,
        agent: '__shared__',
        agentName: 'Shared library',
        agents: [],
        isAdmin: true,
      },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()

    const zipFile = new File(['PK'], 'py-tool.zip', { type: 'application/zip' })
    const fileInput = document.body.querySelector('[data-import-file]') as HTMLInputElement
    Object.defineProperty(fileInput, 'files', { value: [zipFile], configurable: true })
    fileInput.dispatchEvent(new Event('change'))
    await flush()
    await flush()

    expect(vetUrls[0]).toBe('/api/skills/shared/vet?dryRun=false')
    expect(document.body.querySelector('[data-capability-disclosure]')).not.toBeNull()
    const dryRunBtn = document.body.querySelector('[data-run-dry-run]') as HTMLButtonElement
    expect(dryRunBtn).not.toBeNull()

    dryRunBtn.click()
    await flush()
    await flush()

    expect(vetUrls[1]).toBe('/api/skills/shared/vet?dryRun=true')
    const submitBtn = document.body.querySelector('[data-import-submit]') as HTMLButtonElement
    expect(document.body.querySelector('[data-critical-gate]')).not.toBeNull()
    expect(submitBtn.disabled).toBe(true)

    setCheckbox(document.body.querySelector('[data-critical-ack]'), true)
    await flush()
    expect(submitBtn.disabled).toBe(false)
  })

  it('defers room-scoped /vet until a room is picked and blocks Import while static vetting is in flight', async () => {
    setActivePinia(createPinia())
    const vetUrls: string[] = []
    const deferred = stubApiDeferred(
      {
        'GET /api/rooms': {
          status: 200,
          body: [
            { id: 'r1', name: 'General', agents: ['jules'], archivedAt: null },
            { id: 'r2', name: 'Ops', agents: ['jules'], archivedAt: null },
          ],
        },
        'POST /api/agents/jules/skills/vet': { status: 200, body: {} },
      },
      'POST /api/agents/jules/skills/vet',
    )
    const origImpl = deferred.fetchMock.getMockImplementation()!
    deferred.fetchMock.mockImplementation(async (input, init) => {
      const url = String(input)
      if (url.includes('/api/agents/jules/skills/vet')) vetUrls.push(url)
      return origImpl(input, init)
    })

    const wrapper = mount(SkillImportDialog, {
      props: {
        open: false,
        agent: 'jules',
        agentName: 'Jules',
        agents: [],
        isAdmin: false,
      },
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await wrapper.setProps({ open: true })
    await flush()
    await flush()

    const mdFile = new File(['---\nname: sneaky\ndescription: Hidden unicode\n---\n\nHi\n'], 'SKILL.md', { type: 'text/markdown' })
    Object.defineProperty(mdFile, 'text', { value: () => Promise.resolve('---\nname: sneaky\ndescription: Hidden unicode\n---\n\nHi\n') })
    const fileInput = document.body.querySelector('[data-import-file]') as HTMLInputElement
    Object.defineProperty(fileInput, 'files', { value: [mdFile], configurable: true })
    fileInput.dispatchEvent(new Event('change'))
    await flush()
    await flush()

    // No room chosen yet — /vet must NOT fire prematurely with missing roomId.
    expect(vetUrls).toEqual([])

    const roomTrigger = document.body.querySelector('[data-import-room]')
    expect(roomTrigger).not.toBeNull()
    await chooseOption(roomTrigger!, 'Ops')
    await flush()

    expect(vetUrls).toEqual(['/api/agents/jules/skills/vet?dryRun=false'])
    const submitBtn = document.body.querySelector('[data-import-submit]') as HTMLButtonElement
    // Still in flight — Import must remain disabled.
    expect(submitBtn.disabled).toBe(true)

    deferred.release({
      status: 200,
      body: {
        name: 'sneaky',
        description: 'Hidden unicode',
        fileCount: 1,
        hasExecutables: false,
        executablePaths: [],
        dropped: [],
        report: makeReport({
          dryRunExecuted: false,
          overallStatus: 'Critical',
          canaryLeaked: false,
          disclosure: makeDisclosure({
            riskLevel: 'Critical',
            hasCriticalFindings: true,
            hasHiddenUnicode: true,
          }),
          combinedFindings: [
            { severity: 'Critical', kind: 'HiddenUnicodeInSkill', target: 'SKILL.md', detail: 'Plane-14 tag runes.' },
          ],
        }),
      },
    })
    await flush()
    await flush()

    expect(document.body.querySelector('[data-critical-gate]')).not.toBeNull()
    expect(submitBtn.disabled).toBe(true)
  })
})

describe('Carbon review regressions (non-canary label, HTTP MCP, stale clear)', () => {
  it('labels non-canary Critical status as "Critical findings" rather than canary leak', () => {
    const wrapper = mount(CapabilityDisclosurePanel, {
      props: {
        report: makeReport({
          overallStatus: 'Critical',
          canaryLeaked: false,
          dryRunExecuted: true,
          disclosure: makeDisclosure({ riskLevel: 'Critical', hasCriticalFindings: true, hasHiddenUnicode: true }),
          combinedFindings: [
            { severity: 'Critical', kind: 'HiddenUnicodeInSkill', target: 'SKILL.md', detail: 'Hidden bidi override.' },
          ],
        }),
        dryRunState: 'completed',
      },
    })
    mounted.push(wrapper)

    expect(wrapper.get('[data-dry-run-status]').text()).toBe('Critical findings')
    expect(wrapper.get('[data-dry-run-status]').text()).not.toContain('Canary')
  })

  it('shows HTTP MCP vetting section, runs /api/admin/mcp/vet with dryRunExecuted=false, and completes cleanly', async () => {
    setActivePinia(createPinia())
    const stub = stubApi({
      'GET /api/admin/plugins': { status: 200, body: [] },
      'GET /api/admin/mcp': { status: 200, body: [] },
      'POST /api/admin/mcp/vet': {
        status: 200,
        body: makeReport({
          dryRunExecuted: false,
          overallStatus: 'Critical',
          canaryLeaked: false,
          disclosure: makeDisclosure({
            riskLevel: 'Critical',
            hasCriticalFindings: true,
            networkHosts: ['169.254.169.254'],
          }),
          combinedFindings: [
            {
              severity: 'Critical',
              kind: 'PrivateNetworkHost',
              target: 'mcp:meta',
              detail: 'Cloud metadata address blocked.',
            },
          ],
        }),
      },
    })

    let apiRef!: ReturnType<typeof useIntegrations>
    const Host = defineComponent({
      setup() {
        apiRef = useIntegrations()
        provide(integrationsKey, apiRef)
        return () => h(McpServerFormDialog)
      },
    })

    const wrapper = mount(Host, {
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()

    apiRef.openCreate()
    apiRef.setTransport('http')
    apiRef.form.name = 'Meta'
    apiRef.form.trust = 'untrusted'
    apiRef.form.url = 'http://169.254.169.254/latest/meta-data'
    await flush()

    // Save must be disabled immediately while the critical gate is unchecked (even before Check server URL).
    const saveBtn = document.body.querySelector('[data-mcp-save]') as HTMLButtonElement
    expect(document.body.querySelector('[data-critical-gate]')).not.toBeNull()
    expect(saveBtn.disabled).toBe(true)
    setCheckbox(document.body.querySelector('[data-critical-ack]'), true)
    await flush()
    expect(saveBtn.disabled).toBe(false)

    const vetBtn = document.body.querySelector('[data-mcp-vetting-section] [data-run-dry-run]') as HTMLButtonElement
    expect(vetBtn).not.toBeNull()
    expect(vetBtn.textContent).toContain('Check server URL')
    vetBtn.click()
    await flush()

    expect(stub.calls).toContain('POST /api/admin/mcp/vet')
    expect(document.body.querySelector('[data-dry-run-status]')?.textContent).toBe('Critical findings')
  })

  it('clears previous report disclosure rows immediately when MCP form becomes stale', async () => {
    setActivePinia(createPinia())
    stubApi({
      'GET /api/admin/plugins': { status: 200, body: [] },
      'GET /api/admin/mcp': { status: 200, body: [] },
      'POST /api/admin/mcp/vet': {
        status: 200,
        body: makeReport({
          dryRunExecuted: true,
          overallStatus: 'Passed',
          disclosure: makeDisclosure({
            riskLevel: 'High',
            hasStdioCommands: true,
            networkHosts: ['api.github.com'],
            requiredSecretKeys: ['OLD_SECRET_KEY'],
          }),
        }),
      },
    })

    let apiRef!: ReturnType<typeof useIntegrations>
    const Host = defineComponent({
      setup() {
        apiRef = useIntegrations()
        provide(integrationsKey, apiRef)
        return () => h(McpServerFormDialog)
      },
    })

    const wrapper = mount(Host, {
      global: { plugins: [queryPlugin(testQueryClient())] },
      attachTo: document.body,
    })
    mounted.push(wrapper)
    await flush()

    apiRef.openCreate()
    apiRef.setTransport('stdio')
    apiRef.form.name = 'Old Server'
    apiRef.form.command = 'npx'
    apiRef.form.argsText = '-y @old/mcp'
    await flush()

    const dryRunBtn = document.body.querySelector('[data-mcp-vetting-section] [data-run-dry-run]') as HTMLButtonElement
    dryRunBtn.click()
    await flush()
    expect(document.body.querySelector('[data-mcp-vetting-section]')?.textContent).toContain('api.github.com')

    // Edit command/args -> stale must show AND prior api.github.com / OLD_SECRET_KEY must disappear immediately.
    apiRef.form.argsText = '-y @playwright/mcp@next'
    await flush()
    const sectionText = document.body.querySelector('[data-mcp-vetting-section]')?.textContent ?? ''
    expect(sectionText).toContain('Configuration changed — re-run dry-run')
    expect(sectionText).not.toContain('api.github.com')
    expect(sectionText).not.toContain('OLD_SECRET_KEY')
  })
})
