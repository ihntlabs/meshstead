import { api } from '@/shared/api/client'
import type {
  AppBundleResponse,
  AppDetailView,
  AppStateResponse,
  AppSummaryView,
  UpdateAppInput,
} from './types'

export function listApps(): Promise<AppSummaryView[]> {
  return api<AppSummaryView[]>('/api/apps')
}

export function getApp(appId: string): Promise<AppDetailView> {
  return api<AppDetailView>(`/api/apps/${encodeURIComponent(appId)}`)
}

export function getAppBundle(appId: string): Promise<AppBundleResponse> {
  return api<AppBundleResponse>(`/api/apps/${encodeURIComponent(appId)}/bundle`)
}

export function updateApp(appId: string, input: UpdateAppInput): Promise<AppDetailView> {
  return api<AppDetailView>(`/api/apps/${encodeURIComponent(appId)}`, {
    method: 'PUT',
    body: input,
  })
}

export function rollbackAppVersion(appId: string, version: number): Promise<AppDetailView> {
  return api<AppDetailView>(`/api/apps/${encodeURIComponent(appId)}/rollback`, {
    method: 'POST',
    body: { version },
  })
}

export function deleteApp(appId: string): Promise<void> {
  return api<void>(`/api/apps/${encodeURIComponent(appId)}`, {
    method: 'DELETE',
  })
}

export function getAppState(appId: string): Promise<AppStateResponse> {
  return api<AppStateResponse>(`/api/apps/${encodeURIComponent(appId)}/state`)
}

export function putAppStateEntry(appId: string, key: string, value: unknown): Promise<void> {
  return api<void>(`/api/apps/${encodeURIComponent(appId)}/state/${encodeURIComponent(key)}`, {
    method: 'PUT',
    body: { value },
  })
}

export function deleteAppStateEntry(appId: string, key: string): Promise<void> {
  return api<void>(`/api/apps/${encodeURIComponent(appId)}/state/${encodeURIComponent(key)}`, {
    method: 'DELETE',
  })
}
