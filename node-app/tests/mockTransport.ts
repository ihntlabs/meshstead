import { vi } from 'vitest'
import type { BridgeTransport } from '@/lib/bridgeClient'
import type { BridgeSnapshot, NodePolicyConfig, UiBridgeCommand, UiBridgeEvent } from '@/lib/bridgeTypes'

export function defaultPolicy(): NodePolicyConfig {
  return {
    files: 'Ask',
    shell: 'Off',
    screen: 'Off',
    cua: 'Off',
    cuaLeaseMinutes: 5,
    cuaAllowedApps: [],
    cuaDeniedApps: [],
    cuaDriverPath: null,
    allowInRoots: ['C:\\Projects'],
    extraDenyPaths: [],
    extraAskPaths: [],
    allowedEnv: [],
    nativePrompts: true,
    approvalTimeoutSeconds: 90,
  }
}

export function createMockTransport(overrides: Partial<BridgeSnapshot> = {}) {
  let bridgeListener: ((ev: UiBridgeEvent) => void) | null = null
  let sidecarListener: ((running: boolean) => void) | null = null
  let deepLinkListener: ((url: string) => void) | null = null
  const sentCommands: UiBridgeCommand[] = []

  const snapshot: BridgeSnapshot = {
    latestStatus: {
      type: 'status',
      version: '0.2.0',
      tokenStorage: 'windows-dpapi',
      cuaDriverInstalled: true,
      cuaDriverPath: 'C:\\Users\\jeff\\AppData\\Local\\Programs\\Cua\\cua-driver\\bin\\cua-driver.exe',
      status: {
        connected: true,
        serverUrl: 'https://meshstead.example.org',
        deviceId: '11111111-1111-1111-1111-111111111111',
        deviceName: 'Personal Laptop',
        state: 'connected',
        posture: { files: 'Ask', shell: 'Off', allowedRootCount: 1, screen: 'Off', cua: 'Off' },
        pendingApprovals: 0,
      },
    },
    latestPolicy: {
      type: 'policy',
      policy: defaultPolicy(),
    },
    pendingApprovals: [],
    recentLogs: ['Connected to Meshstead'],
    sidecarRunning: true,
    sidecarError: null,
    pendingDeepLink: null,
    ...overrides,
  }

  const transport: BridgeTransport = {
    getSnapshot: vi.fn(async () => snapshot),
    sendCommand: vi.fn(async (cmd) => {
      sentCommands.push(cmd)
      if (cmd.requestId) {
        queueMicrotask(() => {
          bridgeListener?.({
            type: 'command_result',
            requestId: cmd.requestId,
            ok: true,
            message: `${cmd.type} ok`,
          })
        })
      }
    }),
    takePendingDeepLink: vi.fn(async () => null),
    restartSidecar: vi.fn(async () => {}),
    onBridgeEvent: vi.fn(async (fn) => {
      bridgeListener = fn
      return () => {
        bridgeListener = null
      }
    }),
    onSidecarState: vi.fn(async (fn) => {
      sidecarListener = fn
      return () => {
        sidecarListener = null
      }
    }),
    onDeepLink: vi.fn(async (fn) => {
      deepLinkListener = fn
      return () => {
        deepLinkListener = null
      }
    }),
    pickFolder: vi.fn(async () => 'C:\\Users\\jeff\\Documents'),
    getAutostart: vi.fn(async () => false),
    setAutostart: vi.fn(async () => {}),
    openExternalUrl: vi.fn(async () => {}),
  }

  return {
    transport,
    sentCommands,
    emitBridgeEvent: (ev: UiBridgeEvent) => bridgeListener?.(ev),
    emitSidecarState: (running: boolean) => sidecarListener?.(running),
    emitDeepLink: (url: string) => deepLinkListener?.(url),
  }
}

export async function flush() {
  for (let i = 0; i < 10; i++) {
    await Promise.resolve()
  }
}
