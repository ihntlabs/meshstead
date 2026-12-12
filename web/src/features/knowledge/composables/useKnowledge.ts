import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import {
  clipUrlToCollection,
  createCollection,
  deleteCollection,
  deleteDocument,
  getDocumentContent,
  getKnowledgeCapabilities,
  listCollections,
  listDocuments,
  reembedCollection,
  searchCollection,
  triggerCollectionSync,
  updateCollection,
  updateCollectionSource,
  uploadKnowledgeFiles,
  upsertDocument,
} from '../api'
import { syncFolderToCollection, type FolderSyncEntry, type FolderSyncResult } from '../folderSync'
import type {
  ClipKnowledgeUrlInput,
  CreateKnowledgeCollectionInput,
  KnowledgeCollectionView,
  KnowledgeDocumentSummary,
  KnowledgeSearchHit,
  KnowledgeSourceKind,
  KnowledgeUploadResult,
  UpdateKnowledgeCollectionInput,
} from '../types'

export function useKnowledge() {
  const queryClient = useQueryClient()
  const session = useSession()
  const isAdmin = computed(() => session.me?.role === 'Admin')

  const capabilitiesQuery = useQuery({
    queryKey: keys.knowledge.capabilities(),
    queryFn: getKnowledgeCapabilities,
  })
  const directorySyncEnabled = computed(() => capabilitiesQuery.data.value?.directorySyncEnabled ?? false)
  const embeddingsEnabled = computed(() => capabilitiesQuery.data.value?.embeddingsEnabled ?? false)
  const embeddingsModel = computed(() => capabilitiesQuery.data.value?.embeddingsModel ?? null)

  const collectionsQuery = useQuery({
    queryKey: keys.knowledge.collections(),
    queryFn: listCollections,
  })
  const collections = computed(() => collectionsQuery.data.value ?? [])

  const selectedId = ref<string | null>(null)
  watch(
    collections,
    (list) => {
      if (list.length === 0) {
        selectedId.value = null
        return
      }
      if (!selectedId.value || !list.some((c) => c.id === selectedId.value)) {
        selectedId.value = list[0].id
      }
    },
    { immediate: true },
  )

  const selectedCollection = computed<KnowledgeCollectionView | null>(
    () => collections.value.find((c) => c.id === selectedId.value) ?? null,
  )

  // Document browser filters
  const prefixFilter = ref('')
  const tagFilter = ref('')

  const documentsQuery = useQuery({
    queryKey: computed(() =>
      keys.knowledge.documents(selectedId.value ?? '', prefixFilter.value.trim(), tagFilter.value.trim()),
    ),
    queryFn: () =>
      listDocuments(selectedId.value!, {
        prefix: prefixFilter.value.trim() || undefined,
        tag: tagFilter.value.trim() || undefined,
      }),
    enabled: computed(() => !!selectedId.value),
  })
  const documents = computed(() => documentsQuery.data.value ?? [])

  // Collection modal
  const collectionModalOpen = ref(false)
  const editingCollection = ref<KnowledgeCollectionView | null>(null)
  const collectionError = ref<string | null>(null)

  function openNewCollection() {
    editingCollection.value = null
    collectionError.value = null
    collectionModalOpen.value = true
  }

  function openEditCollection(col: KnowledgeCollectionView) {
    editingCollection.value = col
    collectionError.value = null
    collectionModalOpen.value = true
  }

  const saveCollectionMutation = useMutation({
    mutationFn: async (payload: { id?: string; data: CreateKnowledgeCollectionInput | UpdateKnowledgeCollectionInput }) => {
      if (payload.id) return updateCollection(payload.id, payload.data)
      return createCollection(payload.data as CreateKnowledgeCollectionInput)
    },
    onSuccess: async (saved) => {
      collectionModalOpen.value = false
      await queryClient.invalidateQueries({ queryKey: keys.knowledge.root() })
      selectedId.value = saved.id
    },
    onError: (err) => {
      collectionError.value = err instanceof ApiError ? err.message : 'Failed to save collection.'
    },
  })
  const savingCollection = computed(() => saveCollectionMutation.isPending.value)
  const onSaveCollection = (payload: { id?: string; data: CreateKnowledgeCollectionInput | UpdateKnowledgeCollectionInput }) =>
    saveCollectionMutation.mutate(payload)

  const deleteCollectionMutation = useMutation({
    mutationFn: (id: string) => deleteCollection(id),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: keys.knowledge.root() })
    },
  })

  // Document viewer/editor modal
  const docModalOpen = ref(false)
  const docIsNew = ref(false)
  const activeDocPath = ref<string | null>(null)
  const docError = ref<string | null>(null)

  const documentContentQuery = useQuery({
    queryKey: computed(() =>
      keys.knowledge.documentContent(selectedId.value ?? '', activeDocPath.value ?? ''),
    ),
    queryFn: () => getDocumentContent(selectedId.value!, activeDocPath.value!),
    enabled: computed(() => docModalOpen.value && !docIsNew.value && !!selectedId.value && !!activeDocPath.value),
  })
  const activeDoc = computed(() => (docIsNew.value ? null : (documentContentQuery.data.value ?? null)))

  function openDocument(summary: KnowledgeDocumentSummary) {
    if (!selectedId.value) return
    docError.value = null
    docIsNew.value = false
    activeDocPath.value = summary.path
    docModalOpen.value = true
  }

  function openNewDocument() {
    docError.value = null
    docIsNew.value = true
    activeDocPath.value = null
    docModalOpen.value = true
  }

  const saveDocMutation = useMutation({
    mutationFn: (payload: { path: string; title?: string; content: string }) =>
      upsertDocument(selectedId.value!, payload),
    onSuccess: async (saved) => {
      if (selectedId.value) {
        queryClient.setQueryData(keys.knowledge.documentContent(selectedId.value, saved.path), saved)
      }
      activeDocPath.value = saved.path
      docIsNew.value = false
      docModalOpen.value = false
      await queryClient.invalidateQueries({ queryKey: keys.knowledge.root() })
    },
    onError: (err) => {
      docError.value = err instanceof ApiError ? err.message : 'Failed to save document.'
    },
  })
  const savingDoc = computed(() => saveDocMutation.isPending.value)
  const onSaveDoc = (payload: { path: string; title?: string; content: string }) => saveDocMutation.mutate(payload)

  const deleteDocMutation = useMutation({
    mutationFn: (path: string) => deleteDocument(selectedId.value!, path),
    onSuccess: async () => {
      docModalOpen.value = false
      activeDocPath.value = null
      await queryClient.invalidateQueries({ queryKey: keys.knowledge.root() })
    },
  })
  const onDeleteDoc = (path: string) => deleteDocMutation.mutate(path)

  // URL clipper dialog
  const clipDialogOpen = ref(false)
  const clipError = ref<string | null>(null)

  function openClipDialog() {
    clipError.value = null
    clipDialogOpen.value = true
  }

  const clipUrlMutation = useMutation({
    mutationFn: (payload: ClipKnowledgeUrlInput) => clipUrlToCollection(selectedId.value!, payload),
    onSuccess: async (saved) => {
      clipError.value = null
      clipDialogOpen.value = false
      if (selectedId.value) {
        queryClient.setQueryData(keys.knowledge.documentContent(selectedId.value, saved.path), saved)
      }
      await queryClient.invalidateQueries({ queryKey: keys.knowledge.root() })
    },
    onError: (err) => {
      clipError.value = err instanceof ApiError ? err.message : 'Failed to clip URL.'
    },
  })
  const clippingUrl = computed(() => clipUrlMutation.isPending.value)
  const onClipUrl = (payload: ClipKnowledgeUrlInput) => clipUrlMutation.mutate(payload)

  function navigateWikilink(target: string) {
    if (!selectedId.value) return
    const norm = target.trim().toLowerCase()
    const match = documents.value.find((d) => {
      const p = d.path.toLowerCase()
      const noExt = p.replace(/\.md$/i, '')
      const base = noExt.split('/').pop() ?? noExt
      return (
        p === norm ||
        noExt === norm ||
        base === norm ||
        d.title.toLowerCase() === norm ||
        d.aliases.some((a) => a.toLowerCase() === norm)
      )
    })
    if (match) {
      activeDocPath.value = match.path
      docIsNew.value = false
    }
  }

  function filterByTag(tag: string) {
    tagFilter.value = tag
    docModalOpen.value = false
  }

  // Upload & Folder Sync
  const uploadResult = ref<KnowledgeUploadResult | null>(null)
  const folderSyncResult = ref<FolderSyncResult | null>(null)
  const uploadError = ref<string | null>(null)

  const uploadMutation = useMutation({
    mutationFn: (files: File[]) => uploadKnowledgeFiles(selectedId.value!, files),
    onSuccess: async (res) => {
      uploadError.value = null
      folderSyncResult.value = null
      uploadResult.value = res
      await queryClient.invalidateQueries({ queryKey: keys.knowledge.root() })
    },
    onError: (err) => {
      uploadError.value = err instanceof ApiError ? err.message : 'Upload failed.'
    },
  })

  const folderSyncMutation = useMutation({
    mutationFn: (payload: { entries: FolderSyncEntry[]; deleteMissing: boolean }) =>
      syncFolderToCollection(selectedId.value!, payload.entries, { deleteMissing: payload.deleteMissing }),
    onSuccess: async (res) => {
      uploadError.value = null
      uploadResult.value = null
      folderSyncResult.value = res
      await queryClient.invalidateQueries({ queryKey: keys.knowledge.root() })
    },
    onError: (err) => {
      uploadError.value = err instanceof ApiError ? err.message : 'Folder sync failed.'
    },
  })

  const syncSectionOpen = ref(false)

  // Search tester
  const searchQuery = ref('')
  const searchTag = ref('')
  const searchResults = ref<KnowledgeSearchHit[] | null>(null)
  const searchError = ref<string | null>(null)

  const searchMutation = useMutation({
    mutationFn: () =>
      searchCollection(selectedId.value!, {
        query: searchQuery.value.trim() || undefined,
        tag: searchTag.value.trim() || undefined,
      }),
    onSuccess: (res) => {
      searchError.value = null
      searchResults.value = res.results
    },
    onError: (err) => {
      searchError.value = err instanceof ApiError ? err.message : 'Search failed.'
    },
  })

  // Sync source editor
  const sourceKind = ref<KnowledgeSourceKind>('manual')
  const directoryPath = ref('')
  const gitRepoUrl = ref('')
  const gitBranch = ref('')
  const pathPrefix = ref('')
  const authToken = ref('')
  const clearAuthToken = ref(false)
  const rotateWebhookSecret = ref(false)
  const ignoreGlobsText = ref('')
  const syncIntervalMinutes = ref(15)
  const writebackSubfolder = ref('')
  const newWebhookSecret = ref<string | null>(null)
  const syncStatusMsg = ref<string | null>(null)
  const syncErrorMsg = ref<string | null>(null)

  watch(
    selectedCollection,
    (col) => {
      uploadResult.value = null
      folderSyncResult.value = null
      uploadError.value = null
      searchResults.value = null
      searchError.value = null
      newWebhookSecret.value = null
      syncStatusMsg.value = null
      syncErrorMsg.value = null
      if (!col) return
      syncSectionOpen.value = col.source.kind !== 'manual'
      const s = col.source
      sourceKind.value = s.kind
      directoryPath.value = s.directoryPath ?? ''
      gitRepoUrl.value = s.gitRepoUrl ?? ''
      gitBranch.value = s.gitBranch ?? ''
      pathPrefix.value = s.pathPrefix ?? ''
      authToken.value = ''
      clearAuthToken.value = false
      rotateWebhookSecret.value = false
      ignoreGlobsText.value = s.ignoreGlobs.join(', ')
      syncIntervalMinutes.value = s.syncIntervalMinutes ?? 15
      writebackSubfolder.value = s.writebackSubfolder ?? ''
    },
    { immediate: true },
  )

  const saveSourceMutation = useMutation({
    mutationFn: () =>
      updateCollectionSource(selectedId.value!, {
        kind: sourceKind.value,
        directoryPath: sourceKind.value === 'directory' ? directoryPath.value.trim() || null : null,
        gitRepoUrl: sourceKind.value === 'git' ? gitRepoUrl.value.trim() || null : null,
        gitBranch: sourceKind.value === 'git' ? gitBranch.value.trim() || null : null,
        pathPrefix: pathPrefix.value.trim() || null,
        authToken: authToken.value.trim() || undefined,
        clearAuthToken: clearAuthToken.value || undefined,
        rotateWebhookSecret: rotateWebhookSecret.value || undefined,
        ignoreGlobs: ignoreGlobsText.value
          .split(',')
          .map((g) => g.trim())
          .filter(Boolean),
        syncIntervalMinutes: Number(syncIntervalMinutes.value) || 15,
        writebackSubfolder: writebackSubfolder.value.trim() || null,
      }),
    onSuccess: async (res) => {
      syncErrorMsg.value = null
      newWebhookSecret.value = res.webhookSecret ?? null
      authToken.value = ''
      clearAuthToken.value = false
      rotateWebhookSecret.value = false
      syncStatusMsg.value = 'Source settings saved.'
      await queryClient.invalidateQueries({ queryKey: keys.knowledge.collections() })
    },
    onError: (err) => {
      syncErrorMsg.value = err instanceof ApiError ? err.message : 'Failed to save source settings.'
    },
  })

  const syncNowMutation = useMutation({
    mutationFn: () => triggerCollectionSync(selectedId.value!),
    onSuccess: async (res) => {
      syncErrorMsg.value = res.errors.length > 0 ? res.errors.join('; ') : null
      syncStatusMsg.value = `Synced: ${res.upserted} upserted, ${res.unchanged} unchanged, ${res.deleted} deleted.`
      await queryClient.invalidateQueries({ queryKey: keys.knowledge.root() })
    },
    onError: (err) => {
      syncErrorMsg.value = err instanceof ApiError ? err.message : 'Sync failed.'
    },
  })

  const reembedMutation = useMutation({
    mutationFn: () => reembedCollection(selectedId.value!),
    onSuccess: (res) => {
      syncErrorMsg.value = null
      syncStatusMsg.value = `Queued ${res.queued} documents for re-embedding.`
    },
    onError: (err) => {
      syncErrorMsg.value = err instanceof ApiError ? err.message : 'Re-embed failed.'
    },
  })

  return {
    isAdmin,
    capabilitiesQuery,
    directorySyncEnabled,
    embeddingsEnabled,
    embeddingsModel,
    collectionsQuery,
    collections,
    selectedId,
    selectedCollection,
    prefixFilter,
    tagFilter,
    documents,
    collectionModalOpen,
    editingCollection,
    collectionError,
    openNewCollection,
    openEditCollection,
    savingCollection,
    onSaveCollection,
    deleteCollectionMutation,
    docModalOpen,
    docIsNew,
    activeDoc,
    docError,
    openDocument,
    openNewDocument,
    savingDoc,
    onSaveDoc,
    onDeleteDoc,
    clipDialogOpen,
    clipError,
    clippingUrl,
    openClipDialog,
    onClipUrl,
    navigateWikilink,
    filterByTag,
    uploadResult,
    folderSyncResult,
    uploadError,
    uploadMutation,
    folderSyncMutation,
    syncSectionOpen,
    searchQuery,
    searchTag,
    searchResults,
    searchError,
    searchMutation,
    sourceKind,
    directoryPath,
    gitRepoUrl,
    gitBranch,
    pathPrefix,
    authToken,
    clearAuthToken,
    rotateWebhookSecret,
    ignoreGlobsText,
    syncIntervalMinutes,
    writebackSubfolder,
    newWebhookSecret,
    syncStatusMsg,
    syncErrorMsg,
    saveSourceMutation,
    syncNowMutation,
    reembedMutation,
  }
}
