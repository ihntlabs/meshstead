export type AppScopeKind = 'Personal' | 'Group' | 'Org'

export type AppFilter = 'all' | 'mine' | 'groups' | 'everyone'

export const APP_ICON_NAMES = [
  'layout-grid',
  'sprout',
  'wallet',
  'calendar',
  'gauge',
  'check-square',
  'bar-chart',
  'wrench',
  'sparkles',
  'home',
  'book-open',
  'heart',
] as const

export type AppIconName = (typeof APP_ICON_NAMES)[number]

export interface AppVersionRecord {
  version: number
  bundleBytes: number
  bundleSha256: string
  changeNote?: string | null
  publishedByPersonId: string
  publishedByAgentId?: string | null
  publishedAt: string
}

export interface AppSummaryView {
  id: string
  slug: string
  name: string
  description: string
  icon: string
  scopeKind: AppScopeKind
  viewersCanEditData?: boolean
  ownerPersonId: string
  ownerName: string
  groupIds: string[]
  groupNames: string[]
  currentVersion: number
  bundleBytes: number
  canManage: boolean
  canWriteData?: boolean
  createdAt: string
  updatedAt: string
}

export interface AppDetailView extends AppSummaryView {
  bundleSha256: string
  versions: AppVersionRecord[]
  sourceRoomId: string | null
  sourceAgentId: string | null
  sourceWorkspacePath: string | null
}

export interface AppBundleResponse {
  html: string
  version: number
  sha256: string
}

export interface UpdateAppInput {
  name: string
  description: string
  icon: AppIconName
  scopeKind: AppScopeKind
  groupIds: string[]
  viewersCanEditData?: boolean
}

export interface AppStateResponse {
  entries: Record<string, unknown>
}

export interface AppDbQueryResponse {
  columns: string[]
  rows: Record<string, unknown>[]
  rowCount: number
  truncated: boolean
}

export interface AppDbExecResponse {
  rowsAffected: number
  lastInsertRowId: number
}

export interface AppFileView {
  id: string
  fileName: string
  contentType: string
  sizeBytes: number
  sha256: string
  uploadedBy: string
  createdAt: string
}

export interface UploadAppFileInput {
  fileName: string
  contentType?: string
  dataBase64: string
}

export interface AppBridgeSharedList {
  id: string
  name: string
  scopeKind: 'person' | 'room'
  roomName: string | null
  totalCount: number
  doneCount: number
}

export interface AppStorageLimitsView {
  maxDatabaseBytes: number
  maxFileBytes: number
  maxFilesPerApp: number
  maxTotalFileBytesPerApp: number
}
