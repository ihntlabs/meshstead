import { describe, expect, it } from 'vitest'
import { ApiError } from '@/shared/api/client'
import { createQueryClient, STALE_TIME_MS } from '@/shared/query/client'

/** The retry rule the app's client was actually built with, as the query machinery would call it. */
function retryRule() {
  const retry = createQueryClient().getDefaultOptions().queries?.retry
  if (typeof retry !== 'function') throw new Error('the client should decide retries with a function')
  return retry as (failureCount: number, error: Error) => boolean
}

describe('the query client defaults', () => {
  it.each([401, 403, 404])('a_%i_is_not_retried', (status) => {
    expect(retryRule()(0, new ApiError(status, 'No.'))).toBe(false)
  })

  it('a_server_error_or_a_dropped_connection_is_retried_once', () => {
    const retry = retryRule()

    expect(retry(0, new ApiError(500, 'Down.'))).toBe(true)
    expect(retry(1, new ApiError(500, 'Down.'))).toBe(false)
    expect(retry(0, new TypeError('Failed to fetch'))).toBe(true)
    expect(retry(1, new TypeError('Failed to fetch'))).toBe(false)
  })

  it('answers_stay_fresh_for_thirty_seconds_and_refetch_when_the_window_regains_focus', () => {
    const queries = createQueryClient().getDefaultOptions().queries

    expect(STALE_TIME_MS).toBe(30_000)
    expect(queries?.staleTime).toBe(30_000)
    expect(queries?.refetchOnWindowFocus).toBe(true)
  })
})
