import type { ProviderSetting } from './api'

/**
 * The common providers a new provider can start from. Each fills in a name and an address; most save as an
 * OpenAI-compatible provider, while Anthropic saves as `anthropic`, Gemini saves as `gemini`, and ChatGPT signs in as `chatgpt-account`.
 * The id is also the name it suggests.
 */
export type ProviderKind = 'openai-compatible' | 'anthropic' | 'gemini' | 'chatgpt-account'
export type ProviderPreset = {
  id: string
  label: string
  baseUrl: string | null
  group: 'hosted' | 'local' | 'account' | 'other'
  kind?: ProviderKind
}

export const DEFAULT_NEW_PRESET_ID = 'anthropic'

export const providerPresets: ProviderPreset[] = [
  { id: 'anthropic', label: 'Anthropic', baseUrl: 'https://api.anthropic.com', group: 'hosted', kind: 'anthropic' },
  { id: 'openai', label: 'OpenAI', baseUrl: 'https://api.openai.com/v1', group: 'hosted' },
  { id: 'gemini', label: 'Google Gemini', baseUrl: 'https://generativelanguage.googleapis.com', group: 'hosted', kind: 'gemini' },
  { id: 'openrouter', label: 'OpenRouter', baseUrl: 'https://openrouter.ai/api/v1', group: 'hosted' },
  { id: 'deepseek', label: 'DeepSeek', baseUrl: 'https://api.deepseek.com/v1', group: 'hosted' },
  { id: 'groq', label: 'Groq', baseUrl: 'https://api.groq.com/openai/v1', group: 'hosted' },
  { id: 'mistral', label: 'Mistral', baseUrl: 'https://api.mistral.ai/v1', group: 'hosted' },
  { id: 'xai', label: 'xAI', baseUrl: 'https://api.x.ai/v1', group: 'hosted' },
  { id: 'ollama', label: 'Ollama', baseUrl: 'http://localhost:11434/v1', group: 'local' },
  { id: 'lmstudio', label: 'LM Studio', baseUrl: 'http://localhost:1234/v1', group: 'local' },
  { id: 'chatgpt', label: 'ChatGPT account (sign in)', baseUrl: null, group: 'account', kind: 'chatgpt-account' },
  { id: 'other', label: 'Custom OpenAI-compatible', baseUrl: null, group: 'other' },
]

/** Safely parses an http/https provider URL without throwing on malformed configuration strings. */
export function normalizeProviderUrl(raw: string | null): URL | null {
  if (!raw) return null
  const trimmed = raw.trim()
  if (!trimmed) return null
  try {
    const parsed = new URL(trimmed)
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') return null
    if (!parsed.hostname) return null
    return parsed
  } catch {
    return null
  }
}

const normalizedOriginPath = (parsed: URL) =>
  `${parsed.origin.toLowerCase()}${parsed.pathname.replace(/\/+$/, '')}`

const HOSTED_PROVIDER_HOSTS = new Set(
  providerPresets
    .filter((p) => p.group === 'hosted')
    .map((p) => normalizeProviderUrl(p.baseUrl)?.hostname.toLowerCase())
    .filter((host): host is string => Boolean(host)),
)

/** The name a preset suggests: its id, or nothing for Custom. */
export const suggestedName = (p: ProviderPreset) => (p.group === 'other' ? '' : p.id)

/** The preset an existing provider's address matches, if any. */
export function presetFor(baseUrl: string | null): ProviderPreset | null {
  const parsed = normalizeProviderUrl(baseUrl)
  if (!parsed) return null
  const target = normalizedOriginPath(parsed)
  return providerPresets.find((p) => {
    const presetUrl = normalizeProviderUrl(p.baseUrl)
    return presetUrl !== null && normalizedOriginPath(presetUrl) === target
  }) ?? null
}

/** True when a provider may expose Ollama's model inventory, pull, and remove controls. */
export function isOllamaCandidateProvider(p: ProviderSetting): boolean {
  if (p.kind !== 'openai-compatible' || p.keyUnreadable) return false
  const parsed = normalizeProviderUrl(p.baseUrl)
  if (!parsed) return false
  if (HOSTED_PROVIDER_HOSTS.has(parsed.hostname.toLowerCase())) return false
  if (presetFor(p.baseUrl)?.id === 'lmstudio') return false
  if (
    parsed.port === '1234'
    && !p.name.toLowerCase().includes('ollama')
    && !parsed.pathname.toLowerCase().includes('ollama')
  ) {
    return false
  }
  return true
}

/** Resolves the best matching preset for an existing provider setting (fixing edit-mode preset drift). */
export function presetForProvider(provider: { kind: string; baseUrl: string | null }): ProviderPreset {
  if (provider.kind === 'chatgpt-account') return providerPresets.find((p) => p.id === 'chatgpt')!
  if (provider.kind === 'anthropic') return providerPresets.find((p) => p.id === 'anthropic')!
  if (provider.kind === 'gemini') return providerPresets.find((p) => p.id === 'gemini')!
  return presetFor(provider.baseUrl) ?? providerPresets.find((p) => p.id === 'other')!
}

/** Human-readable provider kind label for summary cards and edit headers. */
export function providerKindLabel(provider: { kind: string; baseUrl: string | null }): string {
  if (provider.kind === 'chatgpt-account') return 'ChatGPT account'
  if (provider.kind === 'anthropic') return 'Anthropic'
  if (provider.kind === 'gemini') return 'Google Gemini'
  if (provider.kind !== 'openai-compatible') return provider.kind
  return presetFor(provider.baseUrl)?.label ?? 'Custom OpenAI-compatible'
}
