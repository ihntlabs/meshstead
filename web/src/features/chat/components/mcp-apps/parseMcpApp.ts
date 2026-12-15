import type { TurnPart } from '../../types'
import type { McpAppCsp, McpAppPartData } from './types'

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function asNonEmptyString(value: unknown): string | null {
  if (typeof value !== 'string') return null
  return value.trim().length > 0 ? value : null
}

function asOptionalNullableString(value: unknown): string | null | undefined {
  if (value === undefined || value === null) return value
  return typeof value === 'string' ? value : undefined
}

function asStringList(value: unknown): string[] | undefined {
  if (!Array.isArray(value)) return undefined
  const out = value.filter((item): item is string => typeof item === 'string' && item.trim().length > 0)
  return out.length > 0 ? out : undefined
}

function parseCsp(value: unknown): McpAppCsp | null | undefined {
  if (value === undefined || value === null) return value
  if (!isRecord(value)) return undefined
  return {
    connectDomains: asStringList(value.connectDomains),
    resourceDomains: asStringList(value.resourceDomains),
    frameDomains: asStringList(value.frameDomains),
    baseUriDomains: asStringList(value.baseUriDomains),
  }
}

/** Parses an `mcp-app` v1 TurnPart strictly; returns null for unknown versions or invalid payloads. */
export function parseMcpAppPart(part: TurnPart): McpAppPartData | null {
  const inner = part.part
  if (inner.kind !== 'mcp-app' || inner.kindVersion !== 1 || !isRecord(inner.data)) return null

  const d = inner.data
  const serverId = asNonEmptyString(d.serverId)
  const serverSlug = asNonEmptyString(d.serverSlug)
  const serverName = asNonEmptyString(d.serverName)
  const remoteToolName = asNonEmptyString(d.remoteToolName)
  const resourceUri = asNonEmptyString(d.resourceUri)
  const title = asNonEmptyString(d.title)
  const mimeType = asNonEmptyString(d.mimeType)

  if (!serverId || !serverSlug || !serverName || !remoteToolName || !resourceUri || !title || !mimeType) {
    return null
  }
  if (!resourceUri.toLowerCase().startsWith('ui://')) return null

  return {
    serverId,
    serverSlug,
    serverName,
    remoteToolName,
    resourceUri,
    title,
    artifactId: asOptionalNullableString(d.artifactId),
    mimeType,
    csp: parseCsp(d.csp),
    clipboardWrite: typeof d.clipboardWrite === 'boolean' ? d.clipboardWrite : false,
    prefersBorder: typeof d.prefersBorder === 'boolean' ? d.prefersBorder : true,
    toolInputJson: asOptionalNullableString(d.toolInputJson),
    toolResultText: asOptionalNullableString(d.toolResultText),
    structuredContentJson: asOptionalNullableString(d.structuredContentJson),
    isError: typeof d.isError === 'boolean' ? d.isError : false,
    untrusted: typeof d.untrusted === 'boolean' ? d.untrusted : true,
    source: asOptionalNullableString(d.source),
  }
}
