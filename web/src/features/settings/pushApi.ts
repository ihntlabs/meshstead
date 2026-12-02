import { api } from '@/shared/api/client'

export type PushDeviceView = {
  id: string
  label: string
  addedAt: string
  lastSeenAt: string
  lastPushedAt: string | null
}

export type PushStatusView = {
  vapidPublicKey: string
  devices: PushDeviceView[]
}

export type RegisterPushDeviceBody = {
  endpoint: string
  p256dh: string
  auth: string
  label: string
}

export type SyncPushDeviceResponse = {
  status: 'unknown' | 'active' | 'other-person'
  deviceId: string | null
}

export type TestPushResponse = {
  sent: number
  removed: number
  failed: number
}

export const getPushStatus = () => api<PushStatusView>('/api/me/push')

export const registerPushDevice = (body: RegisterPushDeviceBody) =>
  api<PushDeviceView>('/api/me/push/devices', { method: 'POST', body })

export const syncPushDevice = (endpoint: string) =>
  api<SyncPushDeviceResponse>('/api/me/push/devices/sync', { method: 'POST', body: { endpoint } })

export const deletePushDevice = (deviceId: string) =>
  api(`/api/me/push/devices/${encodeURIComponent(deviceId)}`, { method: 'DELETE' })

export const unsubscribePushDevice = (endpoint: string) =>
  api('/api/me/push/devices/unsubscribe', { method: 'POST', body: { endpoint } })

export const sendTestPush = (deviceId?: string) =>
  api<TestPushResponse>(deviceId ? `/api/me/push/test?deviceId=${encodeURIComponent(deviceId)}` : '/api/me/push/test', { method: 'POST' })
