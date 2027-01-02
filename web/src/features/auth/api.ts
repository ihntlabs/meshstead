import { startAuthentication, startRegistration } from '@simplewebauthn/browser'
import { api } from '@/shared/api/client'

export type Role = 'Admin' | 'Member'
export type Me = { personId: string; displayName: string; role: Role; orgName: string; enabledPlugins?: string[]; appVersion?: string | null; chatFolders?: { id: string; name: string }[] }

export const isPluginEnabled = (me: Me | null | undefined, id: string): boolean =>
  Boolean(me?.enabledPlugins?.includes(id))

export const getMe = () => api<Me>('/api/me')

/** Creates a passkey for the person an invite belongs to, and signs them in. */
export async function registerPasskey(inviteCode: string, timeZone?: string, email?: string | null): Promise<void> {
  const optionsJSON = await api<Parameters<typeof startRegistration>[0]['optionsJSON']>('/api/auth/passkey/register/options', {
    method: 'POST',
    body: { inviteCode },
  })
  const credential = await startRegistration({ optionsJSON })
  await api('/api/auth/passkey/register', { method: 'POST', body: { inviteCode, credential, timeZone: timeZone ?? null, email: email ?? null } })
}

export async function signInWithPasskey(): Promise<void> {
  const optionsJSON = await api<Parameters<typeof startAuthentication>[0]['optionsJSON']>('/api/auth/passkey/signin/options', { method: 'POST' })
  const credential = await startAuthentication({ optionsJSON })
  await api('/api/auth/passkey/signin', { method: 'POST', body: { credential } })
}

export type PasswordAuthChallenge = { twoFactorRequired?: boolean }
export type TotpSignInVerified = { usedRecoveryCode: boolean; remainingRecoveryCodes?: number | null }

/** Signs in with a sign-in name and password. Returns `{ twoFactorRequired: true }` when TOTP is required, otherwise 204 (`undefined`). */
export const signInWithPassword = (name: string, password: string) =>
  api<PasswordAuthChallenge | undefined>('/api/auth/password/signin', { method: 'POST', body: { name, password } })

/** Completes a pending password sign-in or recovery reset using a 6-digit TOTP code or single-use recovery code. */
export const verifyTotpSignIn = (code: string) =>
  api<TotpSignInVerified>('/api/auth/totp/verify', { method: 'POST', body: { code } })

/** Whom an invite is for, whether they already have a sign-in name, and one to suggest when they do not. */
/** `name` is the person's sign-in name when they have one (`hasName`), so a reset shows the name they keep. */
export type InviteInfo = {
  displayName: string
  hasName: boolean
  suggested: string
  name?: string | null
  ssoOnly?: boolean
  isRecovery?: boolean
  hasEmail?: boolean
  totpEnabled?: boolean
}

/** What the register page needs to know about an invite; a 403 when it can no longer be used. */
export const getInvite = (inviteCode: string) => api<InviteInfo>('/api/auth/invite', { method: 'POST', body: { inviteCode } })

/** Sets a name (null when the person already has one) and password from an invite. Returns `{ twoFactorRequired: true }` when TOTP remains active. */
export const registerPassword = (inviteCode: string, name: string | null, password: string, timeZone?: string, email?: string | null) =>
  api<PasswordAuthChallenge | undefined>('/api/auth/password/register', { method: 'POST', body: { inviteCode, name, password, timeZone: timeZone ?? null, email: email ?? null } })

export const requestRecoveryEmail = (emailOrName: string) =>
  api('/api/auth/recovery/request', { method: 'POST', body: { emailOrName } })

export type VerifyEmailResult = { email: string }

export const verifyEmailToken = (token: string) =>
  api<VerifyEmailResult>('/api/auth/email/verify', { method: 'POST', body: { token } })

export const signOut = () => api('/api/auth/signout', { method: 'POST' })
