import type { ChannelBridgePreset } from '../api'

export interface ChannelBridgeCapabilities {
  supportsEdits: boolean
  supportsButtons: boolean
  supportsThreads: boolean
  supportsTyping: boolean
  supportsFiles: boolean
}

export interface ChannelBridgePresetMeta extends ChannelBridgeCapabilities {
  id: ChannelBridgePreset
  label: string
  defaultSlug: string
  defaultDisplayName: string
  outboundUrlPlaceholder: string
  description: string
}

export const CHANNEL_BRIDGE_PRESETS: ChannelBridgePresetMeta[] = [
  {
    id: 'matrix',
    label: 'Matrix',
    defaultSlug: 'matrix',
    defaultDisplayName: 'Matrix',
    outboundUrlPlaceholder: 'https://matrix-bridge.example.com/meshstead/outbound',
    description: 'Bridge Matrix rooms and DMs through a self-hosted Matrix HTTP bridge.',
    supportsEdits: true,
    supportsButtons: false,
    supportsThreads: true,
    supportsTyping: true,
    supportsFiles: true,
  },
  {
    id: 'signal',
    label: 'Signal',
    defaultSlug: 'signal',
    defaultDisplayName: 'Signal',
    outboundUrlPlaceholder: 'https://signal-bridge.example.com/meshstead/outbound',
    description: 'Bridge Signal DMs through a local signal-cli or HTTP bridge daemon.',
    supportsEdits: false,
    supportsButtons: false,
    supportsThreads: false,
    supportsTyping: true,
    supportsFiles: true,
  },
  {
    id: 'whatsapp',
    label: 'WhatsApp',
    defaultSlug: 'whatsapp',
    defaultDisplayName: 'WhatsApp',
    outboundUrlPlaceholder: 'https://whatsapp-bridge.example.com/meshstead/outbound',
    description: 'Bridge WhatsApp chats via Cloud API or a self-hosted HTTP bridge.',
    supportsEdits: false,
    supportsButtons: true,
    supportsThreads: false,
    supportsTyping: false,
    supportsFiles: true,
  },
  {
    id: 'teams',
    label: 'Microsoft Teams',
    defaultSlug: 'teams',
    defaultDisplayName: 'Microsoft Teams',
    outboundUrlPlaceholder: 'https://teams-bridge.example.com/meshstead/outbound',
    description: 'Bridge Microsoft Teams chats and channels via a Bot Framework HTTP relay.',
    supportsEdits: true,
    supportsButtons: true,
    supportsThreads: true,
    supportsTyping: true,
    supportsFiles: true,
  },
  {
    id: 'custom',
    label: 'Custom HTTP',
    defaultSlug: 'custom-bridge',
    defaultDisplayName: 'Custom bridge',
    outboundUrlPlaceholder: 'https://bridge.example.com/meshstead/outbound',
    description: 'Connect any messaging platform speaking the Meshstead bridge-v1 HTTP protocol.',
    supportsEdits: true,
    supportsButtons: true,
    supportsThreads: true,
    supportsTyping: true,
    supportsFiles: false,
  },
]

export const BRIDGE_PRESET_BY_ID: Record<ChannelBridgePreset, ChannelBridgePresetMeta> = {
  matrix: CHANNEL_BRIDGE_PRESETS[0]!,
  signal: CHANNEL_BRIDGE_PRESETS[1]!,
  whatsapp: CHANNEL_BRIDGE_PRESETS[2]!,
  teams: CHANNEL_BRIDGE_PRESETS[3]!,
  custom: CHANNEL_BRIDGE_PRESETS[4]!,
}

export const BRIDGE_SLUG_RE = /^[a-z0-9][a-z0-9-]{1,31}$/

export function slugifyBridgeName(name: string): string {
  const cleaned = name
    .toLowerCase()
    .trim()
    .replace(/[^a-z0-9-]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .replace(/-{2,}/g, '-')
    .slice(0, 32)
  return cleaned
}

export function bridgeInboundUrl(slug: string, providedUrl?: string | null, providedPath?: string | null): string {
  if (providedUrl && providedUrl.trim().length > 0) return providedUrl.trim()
  const path = providedPath && providedPath.trim().length > 0
    ? providedPath.trim()
    : `/api/channels/bridges/${encodeURIComponent(slug)}/inbound`
  if (path.startsWith('http://') || path.startsWith('https://')) return path
  const origin = typeof window !== 'undefined' && window.location?.origin ? window.location.origin : ''
  return `${origin}${path.startsWith('/') ? path : `/${path}`}`
}
