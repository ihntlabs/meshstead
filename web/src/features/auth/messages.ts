import { ApiError } from '@/shared/api/client'

export const INVITE_INVALID = 'This invite link is no longer valid. Request a new one from an admin.'

/** Turns a passkey-ceremony failure into a sentence that says what to do next. */
export function passkeyErrorMessage(error: unknown, action: 'create' | 'use'): string {
  if (error instanceof ApiError && error.status === 403) return INVITE_INVALID
  if (error instanceof ApiError && error.status === 401) return 'This passkey is not registered. Use your invite link to set one up.'
  if (error instanceof Error && error.name === 'NotAllowedError')
    return action === 'create' ? 'Passkey setup was canceled.' : 'Sign-in was canceled.'
  return action === 'create'
    ? `Could not create passkey: ${error instanceof Error ? error.message : 'unknown error'}.`
    : `Sign-in failed: ${error instanceof Error ? error.message : 'unknown error'}.`
}

export const TOO_MANY_TRIES = 'Too many attempts. Try again in a minute.'

/**
 * A refused password request as the person reads it: the problem's own title (the server words every refusal), the rate limit's
 * sentence when a 429 arrives without one, and otherwise what went wrong.
 */
export function problemMessage(error: unknown): string {
  if (error instanceof ApiError) return error.title || (error.status === 429 ? TOO_MANY_TRIES : error.message)
  return `Request failed: ${error instanceof Error ? error.message : 'unknown error'}.`
}

/** How someone signs in, in the words the People and Settings pages use. */
export function signInWays(passkey: boolean, password: boolean, sso = false): string {
  const ways: string[] = []
  if (passkey) ways.push('passkey')
  if (password) ways.push('password')
  if (sso) ways.push('single sign-on')
  if (ways.length === 0) return 'None'
  if (ways.length === 1) return ways[0]!
  if (ways.length === 2) return `${ways[0]} and ${ways[1]}`
  return `${ways.slice(0, -1).join(', ')}, and ${ways[ways.length - 1]}`
}
