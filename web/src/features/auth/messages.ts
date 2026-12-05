import { ApiError } from '@/shared/api/client'

export const INVITE_INVALID = "This invite link isn't valid any more. Ask whoever invited you for a new one."

/** Turns a passkey-ceremony failure into a sentence that says what to do next. */
export function passkeyErrorMessage(error: unknown, action: 'create' | 'use'): string {
  if (error instanceof ApiError && error.status === 403) return INVITE_INVALID
  if (error instanceof ApiError && error.status === 401) return "That passkey isn't registered here. Use the invite link you were sent to set one up."
  if (error instanceof Error && error.name === 'NotAllowedError')
    return action === 'create' ? 'Passkey setup was cancelled. Try again when you are ready.' : 'Sign-in was cancelled. Try again when you are ready.'
  return action === 'create'
    ? `The passkey couldn't be created: ${error instanceof Error ? error.message : 'unknown error'}.`
    : `Sign-in didn't work: ${error instanceof Error ? error.message : 'unknown error'}.`
}

export const TOO_MANY_TRIES = 'Too many tries; wait a minute.'

/**
 * A refused password request as the person reads it: the problem's own title (the server words every refusal), the rate limit's
 * sentence when a 429 arrives without one, and otherwise what went wrong.
 */
export function problemMessage(error: unknown): string {
  if (error instanceof ApiError) return error.title || (error.status === 429 ? TOO_MANY_TRIES : error.message)
  return `That didn't work: ${error instanceof Error ? error.message : 'unknown error'}.`
}

/** How someone signs in, in the words the People and Settings pages use. */
export function signInWays(passkey: boolean, password: boolean, sso = false): string {
  const ways: string[] = []
  if (passkey) ways.push('passkey')
  if (password) ways.push('password')
  if (sso) ways.push('single sign-on')
  if (ways.length === 0) return 'not yet'
  if (ways.length === 1) return ways[0]!
  if (ways.length === 2) return `${ways[0]} and ${ways[1]}`
  return `${ways.slice(0, -1).join(', ')}, and ${ways[ways.length - 1]}`
}
