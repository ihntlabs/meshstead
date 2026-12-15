import { ApiError, api } from '@/shared/api/client'
import type { TurnPart } from './types'
import type { McpAppResourceResponse, McpAppToolCallRequest, McpAppToolCallResponse } from './components/mcp-apps/types'

async function fetchJson<T>(
  path: string,
  options: { method?: 'GET' | 'POST'; body?: unknown; signal?: AbortSignal } = {},
): Promise<T> {
  const { method = 'GET', body, signal } = options
  const response = await fetch(path, {
    method,
    credentials: 'include',
    signal,
    headers:
      body === undefined
        ? { Accept: 'application/json' }
        : { Accept: 'application/json', 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  })

  if (!response.ok) {
    let message = response.statusText || `Request failed (${response.status})`
    let title: string | undefined
    try {
      const problem = (await response.json()) as { title?: string; detail?: string }
      title = problem.title
      message = problem.detail || problem.title || message
    } catch {
      // non-JSON response
    }
    throw new ApiError(response.status, message, title)
  }

  if (response.status === 204) return undefined as T
  const text = await response.text()
  return (text ? JSON.parse(text) : undefined) as T
}

export const listThreadUiParts = (threadId: string) =>
  api<TurnPart[]>(`/api/threads/${encodeURIComponent(threadId)}/ui-parts`)

export const getMcpAppResource = (threadId: string, partId: string, signal?: AbortSignal) =>
  fetchJson<McpAppResourceResponse>(
    `/api/threads/${encodeURIComponent(threadId)}/mcp-apps/${encodeURIComponent(partId)}/resource`,
    { signal },
  )

export const callMcpAppTool = (
  threadId: string,
  partId: string,
  body: McpAppToolCallRequest,
  signal?: AbortSignal,
) =>
  fetchJson<McpAppToolCallResponse>(
    `/api/threads/${encodeURIComponent(threadId)}/mcp-apps/${encodeURIComponent(partId)}/call`,
    { method: 'POST', body, signal },
  )
