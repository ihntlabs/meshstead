import { startAuthentication, startRegistration } from '@simplewebauthn/browser'
import { api } from '@/shared/api/client'

export type Role = 'Admin' | 'Member' | 'Guest'
export type Me = { personId: string; displayName: string; role: Role; circleName: string }

export const getMe = () => api<Me>('/api/me')

/** Creates a passkey for the person an invite belongs to, and signs them in. */
export async function registerPasskey(inviteCode: string): Promise<void> {
  const optionsJSON = await api<Parameters<typeof startRegistration>[0]['optionsJSON']>('/api/auth/passkey/register/options', {
    method: 'POST',
    body: { inviteCode },
  })
  const credential = await startRegistration({ optionsJSON })
  await api('/api/auth/passkey/register', { method: 'POST', body: { inviteCode, credential } })
}

export async function signInWithPasskey(): Promise<void> {
  const optionsJSON = await api<Parameters<typeof startAuthentication>[0]['optionsJSON']>('/api/auth/passkey/signin/options', { method: 'POST' })
  const credential = await startAuthentication({ optionsJSON })
  await api('/api/auth/passkey/signin', { method: 'POST', body: { credential } })
}

export const signOut = () => api('/api/auth/signout', { method: 'POST' })
