export type KnowledgeScopeKind = 'Org' | 'Group' | 'Personal'

export type KnowledgeSourceKind = 'manual' | 'directory' | 'git'

export type KnowledgeSourceView = {
  kind: KnowledgeSourceKind
  directoryPath?: string | null
  gitRepoUrl?: string | null
  gitBranch?: string | null
  pathPrefix?: string | null
  hasAuthToken: boolean
  authTokenLast4?: string | null
  hasWebhookSecret: boolean
  ignoreGlobs: string[]
  syncIntervalMinutes: number
  writebackSubfolder?: string | null
  lastSyncedAt?: string | null
  lastSyncError?: string | null
  lastSyncSummary?: string | null
}

export type KnowledgeCollectionView = {
  id: string
  slug: string
  name: string
  description: string
  scopeKind: KnowledgeScopeKind
  ownerPersonId?: string | null
  groupIds: string[]
  canManage: boolean
  documentCount: number
  chunkCount: number
  totalBytes: number
  source: KnowledgeSourceView
  createdAt: string
  updatedAt: string
}

export type CreateKnowledgeCollectionInput = {
  name: string
  slug?: string
  description?: string
  scopeKind: KnowledgeScopeKind
  groupIds?: string[]
}

export type UpdateKnowledgeCollectionInput = {
  name: string
  slug?: string
  description?: string
  scopeKind?: KnowledgeScopeKind
  groupIds?: string[]
}

export type KnowledgeDocumentSummary = {
  id: string
  collectionId: string
  path: string
  title: string
  sourceUrl?: string | null
  contentType: string
  tags: string[]
  aliases: string[]
  links: string[]
  byteCount: number
  chunkCount: number
  updatedAt: string
}

export type KnowledgeDocumentDetail = KnowledgeDocumentSummary & {
  content: string
  contentHash: string
}

export type UpsertKnowledgeDocumentInput = {
  path: string
  content: string
  title?: string
  contentType?: string
  sourceUrl?: string
}

export type KnowledgeUploadResult = {
  uploaded: number
  skipped: number
  errors: string[]
  documents: KnowledgeDocumentSummary[]
}

export type KnowledgeSearchHit = {
  chunkId: string
  documentId: string
  documentPath: string
  documentTitle: string
  headingPath: string
  tags: string[]
  chunkIndex: number
  text: string
}

export type KnowledgeSearchResponse = {
  results: KnowledgeSearchHit[]
}

export type UpdateKnowledgeSourceInput = {
  kind: KnowledgeSourceKind
  directoryPath?: string | null
  gitRepoUrl?: string | null
  gitBranch?: string | null
  pathPrefix?: string | null
  authToken?: string | null
  clearAuthToken?: boolean
  rotateWebhookSecret?: boolean
  ignoreGlobs?: string[]
  syncIntervalMinutes: number
  writebackSubfolder?: string | null
}

export type KnowledgeCapabilities = {
  directorySyncEnabled: boolean
  embeddingsEnabled: boolean
  embeddingsProvider: string | null
  embeddingsModel: string | null
}

export type DeltaSyncPlanInput = {
  files: { path: string; sha256: string }[]
  deleteMissing?: boolean
}

export type DeltaSyncPlanResponse = {
  uploadPaths: string[]
  unchangedCount: number
  deletePaths: string[]
}

export type DeltaSyncApplyInput = {
  upserts?: { path: string; content: string; title?: string; contentType?: string }[]
  deletes?: string[]
}

export type DeltaSyncApplyResponse = {
  upserted: number
  deleted: number
  queuedEmbeddings: number
}

export type UpdateKnowledgeSourceResponse = {
  source: KnowledgeSourceView
  webhookSecret?: string
}

export type TriggerKnowledgeSyncResponse = {
  upserted: number
  unchanged: number
  deleted: number
  errors: string[]
  syncedAt: string
}

export type ReembedKnowledgeResponse = {
  queued: number
}

export type KnowledgeChunkStatus = 'embedded' | 'stale' | 'missing'

export type KnowledgeChunkView = {
  id: string
  chunkIndex: number
  headingPath: string
  tags: string[]
  text: string
  charCount: number
  status: KnowledgeChunkStatus
  embeddingKey: string | null
  dimensions: number
}

export type KnowledgeDocumentChunksView = {
  documentId: string
  path: string
  embeddingsConfigured: boolean
  activeEmbeddingKey: string | null
  totalChunks: number
  embeddedChunks: number
  staleChunks: number
  chunks: KnowledgeChunkView[]
}

export type ClipKnowledgeUrlInput = {
  url: string
  path?: string
  title?: string
  tags?: string[]
}
