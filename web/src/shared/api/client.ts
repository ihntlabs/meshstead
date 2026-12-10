/**
 * An HTTP failure from the Meshstead API, carrying the status and the server's problem message. `title` is the problem's own title,
 * which `message` prefers over (a problem with a `detail` reads as its detail), so a caller that must tell a refusal the server
 * wrote for a person ("It's already running.") from a generic one ("Conflict") can.
 */
export class ApiError extends Error {
  readonly status: number
  readonly title: string | undefined

  constructor(status: number, message: string, title?: string) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.title = title
  }
}

type Options = { method?: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'; body?: unknown }

export async function api<T = void>(path: string, { method = 'GET', body }: Options = {}): Promise<T> {
  const response = await fetch(path, {
    method,
    credentials: 'include',
    headers: body === undefined ? { Accept: 'application/json' } : { Accept: 'application/json', 'Content-Type': 'application/json' },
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
      // no JSON body
    }
    throw new ApiError(response.status, message, title)
  }

  if (response.status === 204) return undefined as T
  const text = await response.text()
  return (text ? JSON.parse(text) : undefined) as T
}
