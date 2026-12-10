import { api } from '@/shared/api/client'

export type UnitPreference = 'Auto' | 'Imperial' | 'Metric'

export type MyProfile = {
  displayName: string
  timeZone: string
  location: string | null
  units: UnitPreference
  about: string | null
}

export type UpdateMyProfile = MyProfile

export const getMyProfile = () => api<MyProfile>('/api/me/profile')

export const updateMyProfile = (body: UpdateMyProfile) =>
  api<MyProfile>('/api/me/profile', { method: 'PUT', body })

export type MyEmailView = {
  email: string | null
  systemEmailConfigured: boolean
  emailVerified: boolean
  pendingEmail: string | null
}

export const getMyEmail = () => api<MyEmailView>('/api/me/email')

export const updateMyEmail = (email: string | null) =>
  api<MyEmailView>('/api/me/email', { method: 'PUT', body: { email } })

export const resendMyEmailVerification = () =>
  api('/api/me/email/resend-verification', { method: 'POST' })

export const cancelPendingMyEmail = () =>
  api<MyEmailView>('/api/me/email/pending', { method: 'DELETE' })

export type EmailDigestPreference = {
  enabled: boolean
  emailSet: boolean
  systemEmailConfigured: boolean
}

export const getMyEmailDigest = () => api<EmailDigestPreference>('/api/me/email-digest')

export const updateMyEmailDigest = (enabled: boolean) =>
  api<EmailDigestPreference>('/api/me/email-digest', { method: 'PUT', body: { enabled } })
