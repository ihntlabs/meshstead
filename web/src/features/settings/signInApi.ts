import { startAuthentication, startRegistration } from '@simplewebauthn/browser'
import { api } from '@/shared/api/client'

/** How the signed-in person signs in: their chosen name (null while they have none), which ways, a name to offer, and whether their sign-in is within the recent window. */
export type MySignIn = {
  name: string | null
  passkey: boolean
  password: boolean
  suggested: string
  recentSignIn?: boolean
  passkeyCount?: number
  canRemovePassword?: boolean
  ssoOnly?: boolean
  totpEnabled?: boolean
  totpRecoveryCodesRemaining?: number
  totpEnabledAt?: string | null
}

export type TotpSetupStarted = {
  secret: string
  formattedSecret: string
  otpAuthUri: string
  issuer: string
  account: string
  expiresAt: string
}

export type TotpSetupConfirmed = {
  recoveryCodes: string[]
  enabledAt: string
}

export type TotpRecoveryCodesRegenerated = {
  recoveryCodes: string[]
  generatedAt: string
}

export type MySignInInfo = MySignIn

export type PasskeySummary = {
  id: string
  name: string | null
  createdAt: string
  transports: string[]
  isBackedUp: boolean
}

export type MyPasskeysResponse = {
  passkeys: PasskeySummary[]
  canRemoveLast: boolean
}

export type MySessionSummary = {
  id: string
  signInMethod: string
  deviceLabel: string
  isPersistent: boolean
  createdAt: string
  lastSeenAt: string
  isCurrent: boolean
}

export const getMySignIn = () => api<MySignIn>('/api/me/sign-in')

export const changePassword = (currentPassword: string, newPassword: string) =>
  api('/api/me/password', { method: 'POST', body: { currentPassword, newPassword } })

/** Renames the person's sign-in; their current password proves it is them. */
export const renameSignIn = (name: string, password: string) =>
  api('/api/me/sign-in-name', { method: 'POST', body: { name, password } })

/** Gives a passkey-only person a sign-in name and password. Needs a recent sign-in. */
export const addPassword = (name: string, password: string) =>
  api('/api/me/password/new', { method: 'POST', body: { name, password } })

/** Removes the person's password when another usable sign-in method remains. Needs a recent sign-in. */
export const removePassword = () => api('/api/me/password', { method: 'DELETE' })

export const listPasskeys = () => api<MyPasskeysResponse>('/api/me/passkeys')

export async function addPasskey(name?: string): Promise<PasskeySummary> {
  const optionsJSON = await api<Parameters<typeof startRegistration>[0]['optionsJSON']>('/api/me/passkeys/options', {
    method: 'POST',
  })
  const credential = await startRegistration({ optionsJSON })
  return api<PasskeySummary>('/api/me/passkeys', {
    method: 'POST',
    body: { credential, name: name?.trim() || null },
  })
}

export const renamePasskey = (id: string, name: string) =>
  api<PasskeySummary>(`/api/me/passkeys/${encodeURIComponent(id)}`, { method: 'PUT', body: { name } })

export const deletePasskey = (id: string) =>
  api(`/api/me/passkeys/${encodeURIComponent(id)}`, { method: 'DELETE' })

export const listSessions = () => api<MySessionSummary[]>('/api/me/sessions')

export const revokeSession = (id: string) =>
  api(`/api/me/sessions/${encodeURIComponent(id)}`, { method: 'DELETE' })

export const signOutOtherSessions = () =>
  api<{ revokedCount: number }>('/api/me/sessions/sign-out-others', { method: 'POST' })

export async function reverifyPasskey(): Promise<void> {
  const optionsJSON = await api<Parameters<typeof startAuthentication>[0]['optionsJSON']>('/api/me/reverify/passkey/options', {
    method: 'POST',
  })
  const credential = await startAuthentication({ optionsJSON })
  await api('/api/me/reverify/passkey', { method: 'POST', body: { credential } })
}

export const reverifyPassword = (password: string, code?: string) =>
  api('/api/me/reverify/password', { method: 'POST', body: code ? { password, code } : { password } })

export const startTotpSetup = () =>
  api<TotpSetupStarted>('/api/me/totp/setup', { method: 'POST' })

export const confirmTotpSetup = (code: string) =>
  api<TotpSetupConfirmed>('/api/me/totp/confirm', { method: 'POST', body: { code } })

export const regenerateTotpRecoveryCodes = (code: string) =>
  api<TotpRecoveryCodesRegenerated>('/api/me/totp/recovery-codes/regenerate', { method: 'POST', body: { code } })

export const disableTotp = (code: string) =>
  api('/api/me/totp/disable', { method: 'POST', body: { code } })
