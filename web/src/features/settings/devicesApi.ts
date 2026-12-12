import { api } from '@/shared/api/client'

export type UserDeviceView = {
  id: string
  name: string
  slug: string
  tokenPrefix: string
  os: string | null
  arch: string | null
  clientVersion: string | null
  createdAt: string
  lastSeenAt: string | null
  online: boolean
  inGraceWindow: boolean
  filesPosture: 'Off' | 'Ask' | 'AllowInRoots' | string
  shellPosture: 'Off' | 'Ask' | 'Allow' | string
  allowedRootCount: number
  connectedAt: string | null
}

export type MyDevicesResponse = {
  allowPersonalDevices: boolean
  devices: UserDeviceView[]
}

export type PairCodeCreatedView = {
  code: string
  expiresAt: string
  serverUrl: string
  command: string
}

export type RenamedDeviceView = {
  id: string
  name: string
  slug: string
}

export const listMyDevices = () => api<MyDevicesResponse>('/api/me/devices')

export const createDevicePairCode = (name?: string | null) =>
  api<PairCodeCreatedView>('/api/me/devices/pair-codes', {
    method: 'POST',
    body: { name: name?.trim() || null },
  })

export const renameDevice = (deviceId: string, name: string) =>
  api<RenamedDeviceView>(`/api/me/devices/${encodeURIComponent(deviceId)}`, {
    method: 'PATCH',
    body: { name: name.trim() },
  })

export const revokeDevice = (deviceId: string) =>
  api<void>(`/api/me/devices/${encodeURIComponent(deviceId)}`, {
    method: 'DELETE',
  })
