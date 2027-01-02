import { api } from '@/shared/api/client'

export type OllamaCatalogStatus = 'Ok' | 'NotOllama' | 'Unreachable' | 'AuthFailed' | 'Misconfigured'
export type OllamaModelPullStatus = 'Queued' | 'Running' | 'Succeeded' | 'Failed' | 'Cancelled'

export type InstalledOllamaModel = {
  model: string
  sizeBytes: number
  digest: string | null
  modifiedAt: string | null
  family: string | null
  parameterSize: string | null
  quantizationLevel: string | null
  referencedByAgents: string[]
  referencedByCapabilities: string[]
}

export type OllamaCatalogView = {
  provider: string
  status: OllamaCatalogStatus
  models: InstalledOllamaModel[]
  error: string | null
}

export type OllamaModelPull = {
  id: string
  provider: string
  model: string
  status: OllamaModelPullStatus
  phase: string
  currentDigest: string | null
  completedBytes: number
  totalBytes: number
  percent: number | null
  error: string | null
  startedAt: string
  updatedAt: string
  completedAt: string | null
}

export type OllamaModelPullAccepted = {
  id: string
  provider: string
  model: string
  status: OllamaModelPullStatus
  phase: string
  startedAt: string
  url: string
}

const basePath = (provider: string) => `/api/admin/providers/${encodeURIComponent(provider)}/ollama`

export const listOllamaModels = (provider: string) =>
  api<OllamaCatalogView>(`${basePath(provider)}/models`)

export const listOllamaPulls = (provider: string) =>
  api<OllamaModelPull[]>(`${basePath(provider)}/pulls`)

export const startOllamaPull = (provider: string, model: string) =>
  api<OllamaModelPullAccepted>(`${basePath(provider)}/pulls`, {
    method: 'POST',
    body: { model },
  })

export const cancelOllamaPull = (provider: string, pullId: string) =>
  api(`${basePath(provider)}/pulls/${encodeURIComponent(pullId)}`, {
    method: 'DELETE',
  })

export const deleteOllamaModel = (provider: string, model: string) =>
  api(`${basePath(provider)}/models?model=${encodeURIComponent(model)}`, {
    method: 'DELETE',
  })

const CLI_PREFIX_RE = /^(?:ollama\s+(?:pull|run))\s+(.+)$/i

/** Strips a pasted `ollama pull` or `ollama run` prefix and trims surrounding whitespace. */
export function normalizeOllamaModelInput(raw: string): string {
  const trimmed = raw.trim()
  const match = CLI_PREFIX_RE.exec(trimmed)
  return match ? match[1]!.trim() : trimmed
}

export function isOllamaPullActive(status: OllamaModelPullStatus): boolean {
  return status === 'Queued' || status === 'Running'
}

function canonicalOllamaKey(raw: string): string {
  let value = normalizeOllamaModelInput(raw).toLowerCase()
  if (value.startsWith('registry.ollama.ai/library/')) {
    value = value.slice('registry.ollama.ai/library/'.length)
  } else if (value.startsWith('library/')) {
    value = value.slice('library/'.length)
  } else if (value.startsWith('huggingface.co/')) {
    value = `hf.co/${value.slice('huggingface.co/'.length)}`
  }
  const atIndex = value.indexOf('@')
  if (atIndex !== -1) return value
  const lastSlash = value.lastIndexOf('/')
  const tagColon = value.indexOf(':', lastSlash + 1)
  return tagColon === -1 ? `${value}:latest` : value
}

/** Compares two Ollama model tags treating omitted `:latest` and `library/` prefixes as equal. */
export function ollamaModelsEquivalent(a: string, b: string): boolean {
  const left = a.trim()
  const right = b.trim()
  if (!left || !right) return false
  return canonicalOllamaKey(left) === canonicalOllamaKey(right)
}

/** Formats model sizes in decimal SI base-1000 units to match `ollama list` output. */
export function formatModelBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B'
  if (bytes < 1_000) return `${Math.round(bytes)} B`
  if (bytes < 1_000_000) return `${(bytes / 1_000).toFixed(1)} KB`
  if (bytes < 1_000_000_000) return `${(bytes / 1_000_000).toFixed(1)} MB`
  return `${(bytes / 1_000_000_000).toFixed(1)} GB`
}
