import { api } from '@/shared/api/client'

/** How the signed-in person signs in: their chosen name (null while they have none), which ways, a name to offer, and whether their sign-in is within the recent window. */
export type MySignIn = { name: string | null; passkey: boolean; password: boolean; suggested: string; recentSignIn?: boolean }

export const getMySignIn = () => api<MySignIn>('/api/me/sign-in')

export const changePassword = (currentPassword: string, newPassword: string) =>
  api('/api/me/password', { method: 'POST', body: { currentPassword, newPassword } })

/** Renames the person's sign-in; their current password proves it is them. */
export const renameSignIn = (name: string, password: string) => api('/api/me/sign-in-name', { method: 'POST', body: { name, password } })

/** Gives a passkey-only person a sign-in name and password. Needs a recent sign-in. */
export const addPassword = (name: string, password: string) => api('/api/me/password/new', { method: 'POST', body: { name, password } })
