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
