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
