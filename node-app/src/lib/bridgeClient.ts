import { invoke } from '@tauri-apps/api/core'
import { listen } from '@tauri-apps/api/event'
import { disable as disableAutostart, enable as enableAutostart, isEnabled as isAutostartEnabled } from '@tauri-apps/plugin-autostart'
import { open as openDialog } from '@tauri-apps/plugin-dialog'
import { openUrl } from '@tauri-apps/plugin-opener'
import type { BridgeSnapshot, UiBridgeCommand, UiBridgeEvent } from './bridgeTypes'

export interface BridgeTransport {
  getSnapshot(): Promise<BridgeSnapshot>
  sendCommand(command: UiBridgeCommand): Promise<void>
  takePendingDeepLink(): Promise<string | null>
  restartSidecar(): Promise<void>
  onBridgeEvent(handler: (event: UiBridgeEvent) => void): Promise<() => void>
  onSidecarState(handler: (running: boolean) => void): Promise<() => void>
  onDeepLink(handler: (url: string) => void): Promise<() => void>
  pickFolder(): Promise<string | null>
  getAutostart(): Promise<boolean>
  setAutostart(enabled: boolean): Promise<void>
  openExternalUrl(url: string): Promise<void>
}

export function isTauriRuntime(): boolean {
  return typeof window !== 'undefined' && '__TAURI_INTERNALS__' in window
}

export function createTauriBridgeTransport(): BridgeTransport {
  return {
    getSnapshot: () => invoke<BridgeSnapshot>('get_bridge_snapshot'),
    sendCommand: (command) => invoke<void>('send_bridge_command', { command }),
    takePendingDeepLink: () => invoke<string | null>('take_pending_deep_link'),
    restartSidecar: () => invoke<void>('restart_sidecar'),
    onBridgeEvent: (handler) => listen<UiBridgeEvent>('bridge-event', (e) => handler(e.payload)),
    onSidecarState: (handler) => listen<boolean>('sidecar-state', (e) => handler(e.payload)),
    onDeepLink: (handler) => listen<string>('deep-link-url', (e) => handler(e.payload)),
    pickFolder: async () => {
      const selected = await openDialog({ directory: true, multiple: false })
      return typeof selected === 'string' ? selected : null
    },
    getAutostart: () => isAutostartEnabled(),
    setAutostart: async (enabled) => {
      if (enabled) {
        await enableAutostart()
      } else {
        await disableAutostart()
      }
    },
    openExternalUrl: (url) => openUrl(url),
  }
}

export function createBrowserPreviewTransport(): BridgeTransport {
  return {
    getSnapshot: async () => ({
      latestStatus: {
        type: 'status',
        version: 'preview',
        tokenStorage: 'preview',
        cuaDriverInstalled: false,
        status: {
          connected: false,
          serverUrl: null,
          deviceId: null,
          deviceName: null,
          state: 'unpaired',
          posture: { files: 'Ask', shell: 'Off', allowedRootCount: 0, screen: 'Off', cua: 'Off' },
          pendingApprovals: 0,
        },
      },
      latestPolicy: {
        type: 'policy',
        policy: {
          files: 'Ask',
          shell: 'Off',
          screen: 'Off',
          cua: 'Off',
          cuaLeaseMinutes: 5,
          cuaAllowedApps: [],
          cuaDeniedApps: [],
          cuaDriverPath: null,
          allowInRoots: [],
          extraDenyPaths: [],
          extraAskPaths: [],
          allowedEnv: [],
          nativePrompts: true,
          approvalTimeoutSeconds: 90,
          localMcpServers: [],
        },
      },
      pendingApprovals: [],
      recentLogs: ['Browser preview mode (run inside Tauri for live meshstead-node sidecar).'],
      sidecarRunning: false,
      sidecarError: null,
      pendingDeepLink: null,
    }),
    sendCommand: async () => {},
    takePendingDeepLink: async () => null,
    restartSidecar: async () => {},
    onBridgeEvent: async () => () => {},
    onSidecarState: async () => () => {},
    onDeepLink: async () => () => {},
    pickFolder: async () => null,
    getAutostart: async () => false,
    setAutostart: async () => {},
    openExternalUrl: async (url) => {
      window.open(url, '_blank', 'noopener,noreferrer')
    },
  }
}
