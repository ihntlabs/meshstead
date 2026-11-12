import { QueryClient } from '@tanstack/vue-query'
import { ApiError } from '@/shared/api/client'

/** How long a fetched answer counts as fresh. Inside this window, showing a page again does not refetch it. */
export const STALE_TIME_MS = 30_000

/** A request that was refused will be refused again, so asking twice only delays the message. */
const NEVER_RETRIED = new Set([401, 403, 404])

/**
 * Whether a failed query should be tried once more. One retry covers a dropped connection or a server that was
 * restarting. A 401, 403 or 404 is an answer, not a glitch, and is never retried.
 */
export function shouldRetry(failureCount: number, error: unknown): boolean {
  if (error instanceof ApiError && NEVER_RETRIED.has(error.status)) return false
  return failureCount < 1
}

/**
 * Builds a query client with the app's defaults. The app has one, created below and installed in main.ts. Tests
 * build their own so no cached answer leaks from one test into the next.
 */
export function createQueryClient(): QueryClient {
  return new QueryClient({
    defaultOptions: {
      queries: {
        staleTime: STALE_TIME_MS,
        retry: shouldRetry,
        refetchOnWindowFocus: true,
      },
    },
  })
}

/** The app's query client. Code outside a component (the hub connection) uses this one. */
export const queryClient = createQueryClient()
