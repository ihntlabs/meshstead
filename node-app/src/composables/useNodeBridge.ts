import { useEventListener } from '@vueuse/core'
import { computed, onMounted, onUnmounted, shallowRef } from 'vue'
import {
  createBrowserPreviewTransport,
  createTauriBridgeTransport,
  isTauriRuntime,
  type BridgeTransport,
} from '@/lib/bridgeClient'
import type {
  CuaDoctorResult,
  LocalMcpPreset,
  LocalMcpServerConfig,
  McpDoctorResult,
  NodeAdvertisedMcpServer,
  NodeApprovalDecision,
  NodeApprovalPrompt,
  NodeDaemonStatus,
  NodePolicyConfig,
  UiBridgeCommand,
  UiBridgeEvent,
} from '@/lib/bridgeTypes'
import { parsePairDeepLink, type PairDeepLink } from '@/lib/deepLink'

export interface CommandOutcome {
  ok: boolean
  message: string | null
}

const MAX_LOGS = 100

export function useNodeBridge(customTransport?: BridgeTransport) {
  const transport =
    customTransport ?? (isTauriRuntime() ? createTauriBridgeTransport() : createBrowserPreviewTransport())

  const status = shallowRef<NodeDaemonStatus | null>(null)
  const version = shallowRef<string>('0.2.0')
  const tokenStorage = shallowRef<string | null>(null)
  const cuaDriverInstalled = shallowRef<boolean>(false)
  const cuaDriverPath = shallowRef<string | null>(null)
  const policy = shallowRef<NodePolicyConfig | null>(null)
  const pendingApprovals = shallowRef<NodeApprovalPrompt[]>([])
  const recentLogs = shallowRef<string[]>([])
  const cuaDoctor = shallowRef<CuaDoctorResult | null>(null)
  const mcpServers = shallowRef<NodeAdvertisedMcpServer[]>([])
  const mcpPresets = shallowRef<LocalMcpPreset[]>([])
  const mcpDoctorResults = shallowRef<Record<string, McpDoctorResult>>({})
  const pendingPairLink = shallowRef<PairDeepLink | null>(null)
  const sidecarRunning = shallowRef<boolean>(true)
  const sidecarError = shallowRef<string | null>(null)
  const autostartEnabled = shallowRef<boolean>(false)
  const busyAction = shallowRef<string | null>(null)
  const bannerError = shallowRef<string | null>(null)
  const bannerSuccess = shallowRef<string | null>(null)

  const isPaired = computed(() => (status.value?.state ?? 'unpaired') !== 'unpaired')
  const isConnected = computed(() => Boolean(status.value?.connected))

  let requestSeq = 0
  const pendingRequests = new Map<
    string,
    {
      resolve: (outcome: CommandOutcome) => void
      timer: ReturnType<typeof setTimeout>
    }
  >()
  const unlisteners: Array<() => void> = []

  function applyEvent(ev: UiBridgeEvent) {
    switch (ev.type) {
      case 'status':
        if (ev.status) {
          status.value = ev.status
        }
        if (ev.version) {
          version.value = ev.version
        }
        if (ev.tokenStorage !== undefined) {
          tokenStorage.value = ev.tokenStorage ?? null
        }
        if (ev.cuaDriverInstalled !== undefined && ev.cuaDriverInstalled !== null) {
          cuaDriverInstalled.value = ev.cuaDriverInstalled
        }
        if (ev.cuaDriverPath !== undefined) {
          cuaDriverPath.value = ev.cuaDriverPath ?? null
        }
        if (ev.mcpServers !== undefined && ev.mcpServers !== null) {
          mcpServers.value = [...ev.mcpServers]
        }
        break

      case 'policy':
        if (ev.policy) {
          policy.value = ev.policy
        }
        break

      case 'approval_requested':
        if (ev.approval) {
          const incoming = ev.approval
          if (!pendingApprovals.value.some((a) => a.approvalId === incoming.approvalId)) {
            pendingApprovals.value = [...pendingApprovals.value, incoming]
          }
        }
        break

      case 'approval_resolved':
        if (ev.approvalId) {
          pendingApprovals.value = pendingApprovals.value.filter(
            (a) => a.approvalId !== ev.approvalId,
          )
        }
        break

      case 'cua_doctor':
        cuaDoctor.value = {
          ok: Boolean(ev.ok),
          installed: Boolean(ev.cuaDriverInstalled),
          driverPath: ev.cuaDriverPath ?? null,
          message: ev.message ?? '',
          tools: ev.doctorTools ? [...ev.doctorTools] : [],
        }
        if (ev.cuaDriverInstalled !== undefined && ev.cuaDriverInstalled !== null) {
          cuaDriverInstalled.value = ev.cuaDriverInstalled
        }
        if (ev.cuaDriverPath !== undefined) {
          cuaDriverPath.value = ev.cuaDriverPath ?? null
        }
        break

      case 'mcp_presets':
        if (ev.mcpPresets) {
          mcpPresets.value = [...ev.mcpPresets]
        }
        break

      case 'mcp_doctor':
        if (ev.slug) {
          mcpDoctorResults.value = {
            ...mcpDoctorResults.value,
            [ev.slug]: {
              slug: ev.slug,
              ok: Boolean(ev.ok),
              message: ev.message ?? '',
              checks: ev.doctorChecks ? [...ev.doctorChecks] : [],
              tools: ev.doctorTools ? [...ev.doctorTools] : [],
            },
          }
        }
        break

      case 'log':
        if (ev.message) {
          const next = [...recentLogs.value, ev.message]
          recentLogs.value = next.length > MAX_LOGS ? next.slice(next.length - MAX_LOGS) : next
        }
        break

      case 'command_result':
        if (ev.requestId && pendingRequests.has(ev.requestId)) {
          const entry = pendingRequests.get(ev.requestId)!
          pendingRequests.delete(ev.requestId)
          clearTimeout(entry.timer)
          entry.resolve({
            ok: Boolean(ev.ok),
            message: ev.message ?? null,
          })
        }
        break
    }
  }

  function applyDeepLink(rawUrl: string | null) {
    if (!rawUrl) return
    const parsed = parsePairDeepLink(rawUrl)
    if (parsed) {
      pendingPairLink.value = parsed
      bannerError.value = null
    }
  }

  async function sendWithResult(
    actionLabel: string,
    command: Omit<UiBridgeCommand, 'requestId'>,
  ): Promise<CommandOutcome> {
    const requestId = `req_${++requestSeq}`
    busyAction.value = actionLabel
    bannerError.value = null
    bannerSuccess.value = null

    const resultPromise = new Promise<CommandOutcome>((resolve) => {
      const timer = setTimeout(() => {
        if (pendingRequests.has(requestId)) {
          pendingRequests.delete(requestId)
          resolve({ ok: false, message: 'Timed out waiting for meshstead-node response.' })
        }
      }, 20_000)
      pendingRequests.set(requestId, { resolve, timer })
    })

    try {
      await transport.sendCommand({ ...command, requestId })
      const outcome = await resultPromise
      if (!outcome.ok && outcome.message) {
        bannerError.value = outcome.message
      } else if (outcome.ok && outcome.message) {
        bannerSuccess.value = outcome.message
      }
      return outcome
    } catch (err) {
      const pending = pendingRequests.get(requestId)
      if (pending) {
        clearTimeout(pending.timer)
        pendingRequests.delete(requestId)
      }
      const msg = err instanceof Error ? err.message : String(err)
      bannerError.value = msg
      return { ok: false, message: msg }
    } finally {
      if (busyAction.value === actionLabel) {
        busyAction.value = null
      }
    }
  }

  async function refreshState() {
    try {
      const snapshot = await transport.getSnapshot()
      sidecarRunning.value = snapshot.sidecarRunning
      sidecarError.value = snapshot.sidecarError
      recentLogs.value = [...snapshot.recentLogs]
      pendingApprovals.value = [...snapshot.pendingApprovals]
      if (snapshot.latestStatus) applyEvent(snapshot.latestStatus)
      if (snapshot.latestPolicy) applyEvent(snapshot.latestPolicy)

      if (snapshot.sidecarRunning) {
        await transport.sendCommand({ type: 'get_state' }).catch(() => {})
        await transport.sendCommand({ type: 'mcp_presets' }).catch(() => {})
      }
      return snapshot
    } catch {
      return null
    }
  }

  async function initialize() {
    const snapshot = await refreshState()

    try {
      unlisteners.push(await transport.onBridgeEvent(applyEvent))
      unlisteners.push(
        await transport.onSidecarState((running) => {
          sidecarRunning.value = running
          if (running) {
            sidecarError.value = null
          }
        }),
      )
      unlisteners.push(await transport.onDeepLink((url) => applyDeepLink(url)))
    } catch {
      // Event bridge may be unavailable in non-Tauri environments.
    }

    try {
      const dl = (await transport.takePendingDeepLink()) ?? snapshot?.pendingDeepLink ?? null
      applyDeepLink(dl)
    } catch {
      // Ignore if unavailable.
    }

    try {
      autostartEnabled.value = await transport.getAutostart()
    } catch {
      autostartEnabled.value = false
    }
  }

  useEventListener(window, 'keydown', (e: KeyboardEvent) => {
    if (e.key === 'F5' || ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'r')) {
      e.preventDefault()
      void refreshState()
    }
  })

  useEventListener(window, 'contextmenu', (e: MouseEvent) => {
    const target = e.target as HTMLElement | null
    if (target?.closest('input, textarea, pre, code')) {
      return
    }
    e.preventDefault()
  })

  onMounted(() => {
    void initialize()
  })

  onUnmounted(() => {
    for (const unlisten of unlisteners) {
      unlisten()
    }
    unlisteners.length = 0
    for (const entry of pendingRequests.values()) {
      clearTimeout(entry.timer)
    }
    pendingRequests.clear()
  })

  async function pair(serverUrl: string, code: string, deviceName?: string) {
    const outcome = await sendWithResult('pair', {
      type: 'pair',
      serverUrl: serverUrl.trim(),
      code: code.trim(),
      deviceName: deviceName?.trim() || undefined,
    })
    if (outcome.ok) {
      pendingPairLink.value = null
    }
    return outcome
  }

  function unpair() {
    return sendWithResult('unpair', { type: 'unpair' })
  }

  function updatePolicy(nextPolicy: NodePolicyConfig) {
    return sendWithResult('update_policy', {
      type: 'update_policy',
      policy: nextPolicy,
    })
  }

  async function addAllowedFolder() {
    if (!policy.value) return
    const selected = await transport.pickFolder()
    if (!selected) return
    if (policy.value.allowInRoots.some((r) => r.toLowerCase() === selected.toLowerCase())) {
      return
    }
    await updatePolicy({
      ...policy.value,
      allowInRoots: [...policy.value.allowInRoots, selected],
    })
  }

  async function removeAllowedFolder(folder: string) {
    if (!policy.value) return
    await updatePolicy({
      ...policy.value,
      allowInRoots: policy.value.allowInRoots.filter((r) => r !== folder),
    })
  }

  function decideApproval(
    approvalId: string,
    decision: NodeApprovalDecision,
    leaseMinutes?: number,
  ) {
    return sendWithResult(`decide:${approvalId}`, {
      type: 'decide',
      approvalId,
      decision,
      leaseMinutes,
    })
  }

  function revokeCua() {
    return sendWithResult('revoke_cua', { type: 'revoke_cua' })
  }

  function runCuaDoctor() {
    return sendWithResult('cua_doctor', { type: 'cua_doctor' })
  }

  function loadMcpPresets() {
    return sendWithResult('mcp_presets', { type: 'mcp_presets' })
  }

  function addMcpServer(presetId?: string, mcpServer?: LocalMcpServerConfig, slug?: string) {
    return sendWithResult(`add_mcp:${presetId ?? mcpServer?.slug ?? 'custom'}`, {
      type: 'add_mcp_server',
      presetId,
      mcpServer,
      slug,
    })
  }

  function removeMcpServer(slug: string) {
    return sendWithResult(`remove_mcp:${slug}`, {
      type: 'remove_mcp_server',
      slug,
    })
  }

  function runMcpDoctor(slug?: string) {
    return sendWithResult(`mcp_doctor:${slug ?? 'all'}`, {
      type: 'mcp_doctor',
      slug,
    })
  }

  function revokeMcpLease(slug?: string) {
    return sendWithResult(`revoke_mcp:${slug ?? 'all'}`, {
      type: 'revoke_mcp_lease',
      slug,
    })
  }

  function refreshMcpTools(slug?: string) {
    return sendWithResult(`refresh_mcp:${slug ?? 'all'}`, {
      type: 'refresh_mcp_tools',
      slug,
    })
  }

  function updateMcpServer(updated: LocalMcpServerConfig) {
    if (!policy.value) return Promise.resolve({ ok: false, message: 'Policy not loaded.' })
    const list = [...(policy.value.localMcpServers ?? [])]
    const idx = list.findIndex((s) => s.slug.toLowerCase() === updated.slug.toLowerCase())
    if (idx >= 0) {
      list[idx] = updated
    } else {
      list.push(updated)
    }
    return updatePolicy({
      ...policy.value,
      localMcpServers: list,
    })
  }

  function reconnect() {
    return sendWithResult('reconnect', { type: 'reconnect' })
  }

  async function toggleAutostart(nextValue: boolean) {
    try {
      await transport.setAutostart(nextValue)
      autostartEnabled.value = await transport.getAutostart()
    } catch (err) {
      bannerError.value = err instanceof Error ? err.message : 'Could not update login startup.'
    }
  }

  async function restartSidecar() {
    bannerError.value = null
    await transport.restartSidecar()
  }

  function dismissPendingPairLink() {
    pendingPairLink.value = null
  }

  function openExternalUrl(url: string) {
    return transport.openExternalUrl(url)
  }

  return {
    status,
    version,
    tokenStorage,
    cuaDriverInstalled,
    cuaDriverPath,
    policy,
    pendingApprovals,
    recentLogs,
    cuaDoctor,
    mcpServers,
    mcpPresets,
    mcpDoctorResults,
    pendingPairLink,
    sidecarRunning,
    sidecarError,
    autostartEnabled,
    busyAction,
    bannerError,
    bannerSuccess,
    isPaired,
    isConnected,
    refreshState,
    initialize,
    pair,
    unpair,
    updatePolicy,
    addAllowedFolder,
    removeAllowedFolder,
    decideApproval,
    revokeCua,
    runCuaDoctor,
    loadMcpPresets,
    addMcpServer,
    removeMcpServer,
    runMcpDoctor,
    revokeMcpLease,
    refreshMcpTools,
    updateMcpServer,
    reconnect,
    toggleAutostart,
    restartSidecar,
    dismissPendingPairLink,
    openExternalUrl,
  }
}
