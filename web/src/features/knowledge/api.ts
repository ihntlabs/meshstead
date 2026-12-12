import { ApiError, api } from '@/shared/api/client'
import type {
  ClipKnowledgeUrlInput,
  CreateKnowledgeCollectionInput,
  DeltaSyncApplyInput,
  DeltaSyncApplyResponse,
  DeltaSyncPlanInput,
  DeltaSyncPlanResponse,
  KnowledgeCapabilities,
  KnowledgeCollectionView,
  KnowledgeDocumentChunksView,
  KnowledgeDocumentDetail,
  KnowledgeDocumentSummary,
  KnowledgeSearchResponse,
  KnowledgeUploadResult,
  ReembedKnowledgeResponse,
  TriggerKnowledgeSyncResponse,
  UpdateKnowledgeCollectionInput,
  UpdateKnowledgeSourceInput,
  UpdateKnowledgeSourceResponse,
  UpsertKnowledgeDocumentInput,
} from './types'

export const getKnowledgeCapabilities = () => api<KnowledgeCapabilities>('/api/knowledge/capabilities')

export const listCollections = () => api<KnowledgeCollectionView[]>('/api/knowledge/collections')

export const createCollection = (input: CreateKnowledgeCollectionInput) =>
  api<KnowledgeCollectionView>('/api/knowledge/collections', { method: 'POST', body: input })

export const updateCollection = (id: string, input: UpdateKnowledgeCollectionInput) =>
  api<KnowledgeCollectionView>(`/api/knowledge/collections/${encodeURIComponent(id)}`, { method: 'PUT', body: input })

export const deleteCollection = (id: string) =>
  api(`/api/knowledge/collections/${encodeURIComponent(id)}`, { method: 'DELETE' })

export const listDocuments = (collectionId: string, filter?: { prefix?: string; tag?: string }) => {
  const query = new URLSearchParams()
  if (filter?.prefix?.trim()) query.set('prefix', filter.prefix.trim())
  if (filter?.tag?.trim()) query.set('tag', filter.tag.trim())
  const qs = query.toString()
  return api<KnowledgeDocumentSummary[]>(
    `/api/knowledge/collections/${encodeURIComponent(collectionId)}/documents${qs ? `?${qs}` : ''}`,
  )
}

export const getDocumentContent = (collectionId: string, path: string) =>
  api<KnowledgeDocumentDetail>(
    `/api/knowledge/collections/${encodeURIComponent(collectionId)}/documents/content?path=${encodeURIComponent(path)}`,
  )

export const getDocumentChunks = (collectionId: string, path: string) =>
  api<KnowledgeDocumentChunksView>(
    `/api/knowledge/collections/${encodeURIComponent(collectionId)}/documents/chunks?path=${encodeURIComponent(path)}`,
  )

export const reembedDocument = (collectionId: string, path: string) =>
  api<ReembedKnowledgeResponse>(
    `/api/knowledge/collections/${encodeURIComponent(collectionId)}/documents/reembed?path=${encodeURIComponent(path)}`,
    { method: 'POST' },
  )

export const clipUrlToCollection = (collectionId: string, input: ClipKnowledgeUrlInput) =>
  api<KnowledgeDocumentDetail>(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/clip-url`, {
    method: 'POST',
    body: input,
  })

export const upsertDocument = (collectionId: string, input: UpsertKnowledgeDocumentInput) =>
  api<KnowledgeDocumentDetail>(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/documents`, {
    method: 'PUT',
    body: input,
  })

export const deleteDocument = (collectionId: string, path: string) =>
  api(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/documents?path=${encodeURIComponent(path)}`, {
    method: 'DELETE',
  })

export async function uploadKnowledgeFiles(collectionId: string, files: File[]): Promise<KnowledgeUploadResult> {
  const form = new FormData()
  for (const file of files) form.append('files', file)

  const response = await fetch(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/upload`, {
    method: 'POST',
    credentials: 'include',
    body: form,
  })

  if (!response.ok) {
    let message = response.statusText || `Upload failed (${response.status})`
    let title: string | undefined
    try {
      const problem = (await response.json()) as { title?: string; detail?: string }
      title = problem.title
      message = problem.detail || problem.title || message
    } catch {
      // ignore non-JSON body
    }
    throw new ApiError(response.status, message, title)
  }

  return (await response.json()) as KnowledgeUploadResult
}

export const searchCollection = (collectionId: string, body: { query?: string; tag?: string; limit?: number }) =>
  api<KnowledgeSearchResponse>(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/search`, {
    method: 'POST',
    body,
  })

export const updateCollectionSource = (collectionId: string, input: UpdateKnowledgeSourceInput) =>
  api<UpdateKnowledgeSourceResponse>(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/source`, {
    method: 'PUT',
    body: input,
  })

export const triggerCollectionSync = (collectionId: string) =>
  api<TriggerKnowledgeSyncResponse>(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/sync`, {
    method: 'POST',
  })

export const reembedCollection = (collectionId: string) =>
  api<ReembedKnowledgeResponse>(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/reembed`, {
    method: 'POST',
  })

export const planDeltaSync = (collectionId: string, input: DeltaSyncPlanInput) =>
  api<DeltaSyncPlanResponse>(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/sync/plan`, {
    method: 'POST',
    body: input,
  })

export const applyDeltaSync = (collectionId: string, input: DeltaSyncApplyInput) =>
  api<DeltaSyncApplyResponse>(`/api/knowledge/collections/${encodeURIComponent(collectionId)}/sync/apply`, {
    method: 'POST',
    body: input,
  })
