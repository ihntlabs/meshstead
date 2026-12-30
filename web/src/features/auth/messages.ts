import { ApiError } from '@/shared/api/client'

export const INVITE_INVALID = 'This invite link is no longer valid. Request a new one from an admin.'

/** Turns a passkey-ceremony failure into a sentence that says what to do next. */
export function passkeyErrorMessage(error: unknown, action: 'create' | 'use'): string {
  if (error instanceof ApiError && error.status === 403) {
    if (error.title && error.title !== "This invite link isn't valid any more.") return error.title
    return INVITE_INVALID
  }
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

export const OIDC_ERROR_MESSAGES = {
  provider_error: 'Single sign-on was canceled or refused by your identity provider.',
  invalid_state: 'Your sign-in session expired or was invalid. Please try again.',
  not_configured: 'Single sign-on is not configured or is currently disabled.',
  link_session_mismatch: 'Your session changed during sign-in. Please try again.',
  token_invalid: 'Could not verify the response from your identity provider.',
  email_not_verified: 'Your identity provider account does not have a verified email address.',
  domain_not_allowed: 'Your email domain is not allowed to sign in to this organization.',
  already_linked_elsewhere: 'This single sign-on account is already linked to another user.',
  already_linked_other: 'Your account is already linked to a different single sign-on identity.',
  not_provisioned: 'No account exists for this email address. Ask an admin for an invite.',
  provider_unreachable: 'Could not reach the identity provider. Please try again shortly.',
  sign_in_failed: 'Single sign-on could not complete. Please try again.',
  reauth_required: 'Your identity provider did not confirm a fresh sign-in. Please try again.',
  reauth_mismatch: 'The account you signed in with does not match your current account.',
} as const

export type OidcErrorCode = keyof typeof OIDC_ERROR_MESSAGES

export function oidcErrorMessage(code: string): string {
  if (Object.hasOwn(OIDC_ERROR_MESSAGES, code)) {
    return OIDC_ERROR_MESSAGES[code as OidcErrorCode]
  }
  return 'Single sign-on could not complete. Please try again.'
}
