import { api } from '@/shared/api/client'

export interface SharedListSummary {
  id: string
  name: string
  scopeKind: 'person' | 'room'
  roomId: string | null
  roomName: string | null
  roomArchived: boolean
  totalCount: number
  doneCount: number
  updatedAt: string
}

export interface SharedListItem {
  id: string
  text: string
  done: boolean
  addedAt: string
  addedBy: string
  addedByName: string
}

export interface SharedListDetail {
  id: string
  name: string
  scopeKind: 'person' | 'room'
  roomId: string | null
  roomName: string | null
  roomArchived: boolean
  updatedAt: string
  items: SharedListItem[]
}

export function listSharedLists(roomId?: string | null) {
  const qs = roomId ? `?roomId=${encodeURIComponent(roomId)}` : ''
  return api<SharedListSummary[]>(`/api/lists${qs}`)
}

export function getSharedList(listId: string) {
  return api<SharedListDetail>(`/api/lists/${encodeURIComponent(listId)}`)
}

export function createSharedList(input: { name: string; scope: 'person' | 'room'; roomId?: string | null }) {
  return api<{ list: SharedListDetail }>('/api/lists', { method: 'POST', body: input })
}

export function renameSharedList(listId: string, name: string) {
  return api<SharedListDetail>(`/api/lists/${encodeURIComponent(listId)}`, {
    method: 'PATCH',
    body: { name },
  })
}

export function deleteSharedList(listId: string) {
  return api<void>(`/api/lists/${encodeURIComponent(listId)}`, { method: 'DELETE' })
}

export function addSharedListItem(listId: string, text: string) {
  return api<SharedListDetail>(`/api/lists/${encodeURIComponent(listId)}/items`, {
    method: 'POST',
    body: { text },
  })
}

export function updateSharedListItem(listId: string, itemId: string, input: { text?: string; done?: boolean }) {
  return api<SharedListDetail>(`/api/lists/${encodeURIComponent(listId)}/items/${encodeURIComponent(itemId)}`, {
    method: 'PATCH',
    body: input,
  })
}

export function deleteSharedListItem(listId: string, itemId: string) {
  return api<SharedListDetail>(`/api/lists/${encodeURIComponent(listId)}/items/${encodeURIComponent(itemId)}`, {
    method: 'DELETE',
  })
}

export function clearCompletedListItems(listId: string) {
  return api<SharedListDetail>(`/api/lists/${encodeURIComponent(listId)}/clear-completed`, {
    method: 'POST',
  })
}
