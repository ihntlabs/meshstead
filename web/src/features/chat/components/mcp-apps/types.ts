export interface McpAppCsp {
  connectDomains?: string[] | null
  resourceDomains?: string[] | null
  frameDomains?: string[] | null
  baseUriDomains?: string[] | null
}

export interface McpAppPartData {
  serverId: string
  serverSlug: string
  serverName: string
  remoteToolName: string
  resourceUri: string
  title: string
  artifactId?: string | null
  mimeType: string
  csp?: McpAppCsp | null
  clipboardWrite: boolean
  prefersBorder: boolean
  toolInputJson?: string | null
  toolResultText?: string | null
  structuredContentJson?: string | null
  isError: boolean
  untrusted: boolean
  source?: string | null
}

export interface McpAppResourceResponse {
  html: string
  mimeType: string
  csp?: McpAppCsp | null
  clipboardWrite?: boolean
  prefersBorder?: boolean
  serverName: string
  untrusted: boolean
}

export interface McpAppToolCallRequest {
  toolName: string
  arguments: Record<string, unknown>
  confirmed: boolean
}

export interface McpAppToolCallContentItem {
  type: string
  text?: string
  [k: string]: unknown
}

export interface McpAppToolCallResponse {
  status: 'completed' | 'confirmation_required'
  requiresConfirmation: boolean
  confirmationReason?: string | null
  toolEffect?: string
  isError: boolean
  content: McpAppToolCallContentItem[]
  structuredContent?: Record<string, unknown> | null
}

export type JsonRpcId = string | number

export interface JsonRpcRequest {
  jsonrpc: '2.0'
  id?: JsonRpcId
  method: string
  params?: unknown
}

export interface JsonRpcSuccessResponse {
  jsonrpc: '2.0'
  id: JsonRpcId
  result: unknown
}

export interface JsonRpcErrorResponse {
  jsonrpc: '2.0'
  id: JsonRpcId
  error: {
    code: number
    message: string
    data?: unknown
  }
}

export interface McpAppConfirmRequest {
  serverName: string
  toolName: string
  arguments: Record<string, unknown>
  toolEffect?: string
  reason?: string | null
  untrusted: boolean
}
