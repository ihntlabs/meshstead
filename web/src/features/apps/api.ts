import { api, ApiError } from '@/shared/api/client'
import type {
  AppBundleResponse,
  AppDbExecResponse,
  AppDbQueryResponse,
  AppDetailView,
  AppFileView,
  AppStateResponse,
  AppStorageLimitsView,
  AppSummaryView,
  UpdateAppInput,
  UploadAppFileInput,
} from './types'

export function getAppLimits(): Promise<AppStorageLimitsView> {
  return api<AppStorageLimitsView>('/api/apps/limits')
}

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

export function queryAppDb(appId: string, sql: string, params: unknown[] = []): Promise<AppDbQueryResponse> {
  return api<AppDbQueryResponse>(`/api/apps/${encodeURIComponent(appId)}/db/query`, {
    method: 'POST',
    body: { sql, params },
  })
}

export function execAppDb(appId: string, sql: string, params: unknown[] = []): Promise<AppDbExecResponse> {
  return api<AppDbExecResponse>(`/api/apps/${encodeURIComponent(appId)}/db/exec`, {
    method: 'POST',
    body: { sql, params },
  })
}

export function listAppFiles(appId: string): Promise<AppFileView[]> {
  return api<AppFileView[]>(`/api/apps/${encodeURIComponent(appId)}/files`)
}

export function uploadAppFile(appId: string, input: UploadAppFileInput): Promise<AppFileView> {
  return api<AppFileView>(`/api/apps/${encodeURIComponent(appId)}/files`, {
    method: 'POST',
    body: input,
  })
}

export async function getAppFileBlob(appId: string, fileId: string): Promise<Blob> {
  const response = await fetch(
    `/api/apps/${encodeURIComponent(appId)}/files/${encodeURIComponent(fileId)}`,
    {
      method: 'GET',
      credentials: 'include',
    },
  )
  if (!response.ok) {
    let message = response.statusText || `Request failed (${response.status})`
    let title: string | undefined
    try {
      const problem = (await response.json()) as { title?: string; detail?: string }
      title = problem.title
      message = problem.detail || problem.title || message
    } catch {
      // no JSON body
    }
    throw new ApiError(response.status, message, title)
  }
  return response.blob()
}

export function deleteAppFile(appId: string, fileId: string): Promise<void> {
  return api<void>(`/api/apps/${encodeURIComponent(appId)}/files/${encodeURIComponent(fileId)}`, {
    method: 'DELETE',
  })
}
