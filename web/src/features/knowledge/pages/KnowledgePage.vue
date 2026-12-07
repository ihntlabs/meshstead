<script setup lang="ts">
import { FolderSync, Plus, RefreshCw, Search, Sparkles, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, ref, watch } from 'vue'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import {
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
import CollectionEditorModal from '../components/CollectionEditorModal.vue'
import DocumentViewerModal from '../components/DocumentViewerModal.vue'
import UploadDropzone from '../components/UploadDropzone.vue'
import type {
  CreateKnowledgeCollectionInput,
  KnowledgeCollectionView,
  KnowledgeDocumentDetail,
  KnowledgeDocumentSummary,
  KnowledgeSearchHit,
  KnowledgeSourceKind,
  KnowledgeUploadResult,
  UpdateKnowledgeCollectionInput,
} from '../types'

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
const activeDoc = ref<KnowledgeDocumentDetail | null>(null)
const docError = ref<string | null>(null)

async function openDocument(summary: KnowledgeDocumentSummary) {
  if (!selectedId.value) return
  docError.value = null
  docIsNew.value = false
  activeDoc.value = await getDocumentContent(selectedId.value, summary.path)
  docModalOpen.value = true
}

function openNewDocument() {
  docError.value = null
  docIsNew.value = true
  activeDoc.value = null
  docModalOpen.value = true
}

const saveDocMutation = useMutation({
  mutationFn: (payload: { path: string; title?: string; content: string }) =>
    upsertDocument(selectedId.value!, payload),
  onSuccess: async (saved) => {
    activeDoc.value = saved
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
    activeDoc.value = null
    await queryClient.invalidateQueries({ queryKey: keys.knowledge.root() })
  },
})
const onDeleteDoc = (path: string) => deleteDocMutation.mutate(path)

async function navigateWikilink(target: string) {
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
    activeDoc.value = await getDocumentContent(selectedId.value, match.path)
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

const syncSectionEl = ref<HTMLDetailsElement | null>(null)
const syncSectionOpen = ref(false)

async function openSyncSection() {
  syncSectionOpen.value = true
  await nextTick()
  syncSectionEl.value?.scrollIntoView({ behavior: 'smooth', block: 'nearest' })
}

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
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <div class="flex flex-wrap items-center gap-2">
          <h2 class="text-lg font-semibold">Knowledge Collections</h2>
          <Badge v-if="capabilitiesQuery.data.value" :variant="embeddingsEnabled ? 'default' : 'secondary'" class="text-xs">
            {{ embeddingsEnabled ? `Hybrid search (FTS + Vector${embeddingsModel ? ` · ${embeddingsModel}` : ''})` : 'Full-text search only' }}
          </Badge>
          <router-link
            v-if="capabilitiesQuery.data.value && !embeddingsEnabled && isAdmin"
            to="/admin/agents?tab=capabilities#embeddings"
            class="text-xs text-muted-foreground underline hover:text-foreground"
          >
            Configure embeddings →
          </router-link>
        </div>
        <p class="text-sm text-muted-foreground">
          Reference libraries of Obsidian vaults, Markdown notes, and PDFs your agents can search.
        </p>
      </div>
      <Button data-new-collection-btn @click="openNewCollection">
        <Plus class="mr-1.5 size-4" />
        New collection
      </Button>
    </div>

    <div v-if="collectionsQuery.isLoading.value" class="text-sm text-muted-foreground">Loading collections…</div>

    <div v-else-if="collections.length === 0" class="rounded-xl border border-dashed p-8 text-center">
      <p class="text-sm text-muted-foreground">No knowledge collections yet.</p>
      <Button class="mt-3" variant="outline" @click="openNewCollection">Create your first collection</Button>
    </div>

    <div v-else class="grid gap-6 lg:grid-cols-[260px_minmax(0,1fr)]">
      <!-- Collections list -->
      <div class="grid min-w-0 content-start gap-2">
        <button
          v-for="col in collections"
          :key="col.id"
          type="button"
          class="flex w-full cursor-pointer flex-col gap-1.5 rounded-xl border p-3 text-left transition-colors"
          :class="col.id === selectedId ? 'border-primary bg-primary/5' : 'bg-card hover:bg-muted/50'"
          @click="selectedId = col.id"
        >
          <div class="flex items-start justify-between gap-2">
            <span class="font-medium leading-snug">{{ col.name }}</span>
            <Badge variant="outline" class="shrink-0 text-[10px]">{{ col.scopeKind }}</Badge>
          </div>
          <div class="flex flex-wrap items-center gap-1.5 text-xs text-muted-foreground">
            <Badge variant="secondary" class="text-[10px]">{{ col.source.kind }}</Badge>
            <span>{{ col.documentCount }} docs</span>
            <span>·</span>
            <span>{{ col.chunkCount }} chunks</span>
          </div>
        </button>
      </div>

      <!-- Selected collection detail -->
      <div v-if="selectedCollection" class="grid min-w-0 gap-6">
        <Card class="min-w-0">
          <CardHeader class="flex flex-wrap items-start justify-between gap-4">
            <div class="min-w-0 flex-1">
              <CardTitle>{{ selectedCollection.name }}</CardTitle>
              <CardDescription>
                <span class="font-mono text-xs">{{ selectedCollection.slug }}</span>
                <template v-if="selectedCollection.description"> — {{ selectedCollection.description }}</template>
              </CardDescription>
            </div>
            <div v-if="selectedCollection.canManage" class="flex shrink-0 gap-2">
              <Button
                v-if="selectedCollection.source.kind !== 'manual'"
                size="sm"
                variant="outline"
                :disabled="syncNowMutation.isPending.value"
                @click="syncNowMutation.mutate()"
              >
                <RefreshCw class="mr-1.5 size-3.5" />
                Sync now
              </Button>
              <Button size="sm" variant="outline" @click="openEditCollection(selectedCollection)">Edit</Button>
              <Button
                size="sm"
                variant="destructive"
                @click="deleteCollectionMutation.mutate(selectedCollection.id)"
              >
                <Trash2 class="size-3.5" />
              </Button>
            </div>
          </CardHeader>

          <CardContent class="grid min-w-0 gap-4">
            <div
              v-if="selectedCollection.canManage && selectedCollection.documentCount === 0"
              class="rounded-xl border bg-muted/30 p-3.5 text-xs text-muted-foreground"
            >
              <div class="font-medium text-foreground">Ways to populate this collection</div>
              <ul class="mt-1.5 grid gap-1 sm:grid-cols-3">
                <li>1. <strong class="text-foreground">Import / sync folder</strong> to pull an Obsidian vault or notes folder directly.</li>
                <li>2. <strong class="text-foreground">Drop files / .zip</strong> for individual Markdown, text, or PDF files.</li>
                <li>
                  3.
                  <button
                    type="button"
                    class="cursor-pointer font-semibold text-foreground underline hover:text-primary"
                    @click="openSyncSection"
                  >
                    Connect Git repo{{ directorySyncEnabled ? ' or server folder' : '' }}
                  </button>
                  for automatic background sync.
                </li>
              </ul>
            </div>

            <UploadDropzone
              v-if="selectedCollection.canManage"
              :uploading="uploadMutation.isPending.value || folderSyncMutation.isPending.value"
              :result="uploadResult"
              :folder-result="folderSyncResult"
              :error="uploadError"
              @upload="uploadMutation.mutate($event)"
              @sync-folder="folderSyncMutation.mutate($event)"
            />

            <!-- Document browser -->
            <div class="flex flex-wrap items-center gap-2">
              <Input v-model="prefixFilter" placeholder="Filter by path prefix…" class="min-w-0 flex-1 sm:max-w-xs" />
              <Input v-model="tagFilter" placeholder="Filter by #tag…" class="min-w-0 flex-1 sm:max-w-[180px]" />
              <Button v-if="selectedCollection.canManage" size="sm" variant="outline" class="ml-auto shrink-0" @click="openNewDocument">
                <Plus class="mr-1 size-3.5" />
                New note
              </Button>
            </div>

            <div v-if="documents.length === 0" class="rounded-lg border border-dashed py-6 text-center text-sm text-muted-foreground">
              No documents match the current filter.
            </div>
            <div v-else class="min-w-0 divide-y overflow-hidden rounded-lg border">
              <button
                v-for="doc in documents"
                :key="doc.id"
                type="button"
                class="flex w-full min-w-0 cursor-pointer items-center justify-between gap-3 px-3 py-2.5 text-left hover:bg-muted/50"
                @click="openDocument(doc)"
              >
                <div class="min-w-0 flex-1">
                  <div class="truncate text-sm font-medium">{{ doc.title }}</div>
                  <div class="truncate font-mono text-xs text-muted-foreground">{{ doc.path }}</div>
                  <div v-if="doc.tags.length > 0" class="mt-1 flex flex-wrap gap-1">
                    <Badge v-for="t in doc.tags" :key="t" variant="secondary" class="text-[10px]">#{{ t }}</Badge>
                  </div>
                </div>
                <div class="shrink-0 text-right text-xs text-muted-foreground">
                  <div>{{ doc.chunkCount }} chunks</div>
                  <div>{{ Math.max(1, Math.round(doc.byteCount / 1024)) }} KB</div>
                </div>
              </button>
            </div>
          </CardContent>
        </Card>

        <!-- Live Search Tester (progressive disclosure) -->
        <details class="rounded-xl border bg-card text-card-foreground">
          <summary class="flex cursor-pointer items-center gap-2 px-6 py-4 text-base font-semibold">
            <Search class="size-4" />
            Search tester
          </summary>
          <div class="grid gap-3 border-t px-6 py-4">
            <p class="text-sm text-muted-foreground">Test hybrid full-text and semantic search against this collection.</p>
            <form class="flex flex-wrap gap-2" @submit.prevent="searchMutation.mutate()">
              <Input v-model="searchQuery" placeholder="Search query…" class="min-w-[200px] flex-1" />
              <Input v-model="searchTag" placeholder="Optional #tag" class="w-36" />
              <Button type="submit" :disabled="searchMutation.isPending.value || (!searchQuery.trim() && !searchTag.trim())">
                Search
              </Button>
            </form>
            <p v-if="searchError" class="text-xs text-destructive">{{ searchError }}</p>
            <div v-if="searchResults !== null" class="grid gap-2">
              <p v-if="searchResults.length === 0" class="text-sm text-muted-foreground">No matching chunks found.</p>
              <div v-for="hit in searchResults" :key="hit.chunkId" class="rounded-lg border p-3 text-xs">
                <div class="flex items-center justify-between gap-2 font-medium">
                  <span>{{ hit.documentTitle }}</span>
                  <span class="font-mono text-muted-foreground">{{ hit.documentPath }}</span>
                </div>
                <div v-if="hit.headingPath" class="text-muted-foreground">{{ hit.headingPath }}</div>
                <p class="mt-1.5 whitespace-pre-wrap text-foreground/90">{{ hit.text }}</p>
              </div>
            </div>
          </div>
        </details>

        <!-- Sync & Advanced (progressive disclosure) -->
        <details
          v-if="selectedCollection.canManage"
          ref="syncSectionEl"
          :open="syncSectionOpen"
          class="rounded-xl border bg-card text-card-foreground"
          @toggle="syncSectionOpen = ($event.target as HTMLDetailsElement).open"
        >
          <summary class="flex cursor-pointer items-center gap-2 px-6 py-4 text-base font-semibold">
            <FolderSync class="size-4" />
            Sync &amp; Advanced
          </summary>
          <div class="grid gap-4 border-t px-6 py-4">
            <p class="text-sm text-muted-foreground">
              Connect a Git repository or synced folder to keep this collection up to date.
            </p>

            <div class="flex flex-wrap gap-3 text-sm">
              <label class="flex cursor-pointer items-center gap-2 rounded-lg border px-3 py-1.5">
                <input v-model="sourceKind" type="radio" value="manual" />
                <span>Manual</span>
              </label>
              <label
                v-if="directorySyncEnabled || selectedCollection.source.kind === 'directory'"
                class="flex cursor-pointer items-center gap-2 rounded-lg border px-3 py-1.5"
              >
                <input v-model="sourceKind" type="radio" value="directory" />
                <span>Directory</span>
              </label>
              <label class="flex cursor-pointer items-center gap-2 rounded-lg border px-3 py-1.5">
                <input v-model="sourceKind" type="radio" value="git" />
                <span>Git</span>
              </label>
            </div>

            <div v-if="sourceKind === 'directory'" class="grid gap-1.5">
              <label for="ks-dir" class="text-sm font-medium">Directory path</label>
              <Input id="ks-dir" v-model="directoryPath" placeholder="/knowledge-sources/vault" />
            </div>

            <div v-if="sourceKind === 'git'" class="grid gap-3 sm:grid-cols-2">
              <div class="grid gap-1.5 sm:col-span-2">
                <label for="ks-git-url" class="text-sm font-medium">Git repository URL</label>
                <Input id="ks-git-url" v-model="gitRepoUrl" placeholder="https://github.com/org/docs.git" />
              </div>
              <div class="grid gap-1.5">
                <label for="ks-git-branch" class="text-sm font-medium">Branch</label>
                <Input id="ks-git-branch" v-model="gitBranch" placeholder="main" />
              </div>
              <div class="grid gap-1.5">
                <label for="ks-prefix" class="text-sm font-medium">Path prefix (optional)</label>
                <Input id="ks-prefix" v-model="pathPrefix" placeholder="docs/" />
              </div>
              <div class="grid gap-1.5 sm:col-span-2">
                <label for="ks-token" class="text-sm font-medium">
                  Auth token
                  <span v-if="selectedCollection.source.hasAuthToken" class="text-xs text-muted-foreground">
                    (saved: ****{{ selectedCollection.source.authTokenLast4 }})
                  </span>
                </label>
                <Input id="ks-token" v-model="authToken" type="password" placeholder="Leave blank to keep existing" />
                <label v-if="selectedCollection.source.hasAuthToken" class="flex items-center gap-2 text-xs">
                  <input v-model="clearAuthToken" type="checkbox" class="check" />
                  <span>Clear saved auth token</span>
                </label>
              </div>
            </div>

            <details class="rounded-lg border px-3 py-2 text-sm">
              <summary class="cursor-pointer font-medium text-muted-foreground hover:text-foreground">
                Advanced sync &amp; indexing
              </summary>
              <div class="mt-3 grid gap-3">
                <div v-if="sourceKind !== 'manual'" class="grid gap-3 sm:grid-cols-3">
                  <div class="grid gap-1.5 sm:col-span-2">
                    <label for="ks-ignore" class="text-sm font-medium">Ignore globs</label>
                    <Input id="ks-ignore" v-model="ignoreGlobsText" placeholder=".obsidian/**, .trash/**, .git/**" />
                  </div>
                  <div class="grid gap-1.5">
                    <label for="ks-interval" class="text-sm font-medium">Sync interval (min)</label>
                    <Input id="ks-interval" v-model.number="syncIntervalMinutes" type="number" min="1" />
                  </div>
                  <div class="grid gap-1.5 sm:col-span-2">
                    <label for="ks-writeback" class="text-sm font-medium">Inbox writeback subfolder (optional)</label>
                    <Input id="ks-writeback" v-model="writebackSubfolder" placeholder="Inbox" />
                  </div>
                  <label class="flex items-center gap-2 self-end pb-2 text-xs">
                    <input v-model="rotateWebhookSecret" type="checkbox" class="check" />
                    <span>Rotate webhook secret</span>
                  </label>
                </div>
                <div class="flex flex-wrap items-center justify-between gap-2 border-t pt-3">
                  <span class="text-xs text-muted-foreground">
                    {{ embeddingsEnabled ? 'Rebuild search embeddings for all documents in this collection.' : 'Enable an embedding model in Agents, Models & Usage → Capabilities to generate vector embeddings.' }}
                  </span>
                  <Button
                    size="sm"
                    variant="outline"
                    :disabled="!embeddingsEnabled || reembedMutation.isPending.value"
                    @click="reembedMutation.mutate()"
                  >
                    <Sparkles class="mr-1.5 size-3.5" />
                    Re-embed
                  </Button>
                </div>
              </div>
            </details>

            <div v-if="newWebhookSecret" class="rounded-lg border border-amber-500/40 bg-amber-500/10 p-3 text-xs">
              <div class="font-semibold">New webhook secret (shown once):</div>
              <code class="mt-1 block break-all font-mono">{{ newWebhookSecret }}</code>
            </div>

            <div v-if="selectedCollection.source.lastSyncedAt || selectedCollection.source.lastSyncError" class="text-xs text-muted-foreground">
              <div v-if="selectedCollection.source.lastSyncedAt">
                Last synced: {{ new Date(selectedCollection.source.lastSyncedAt).toLocaleString() }}
                <span v-if="selectedCollection.source.lastSyncSummary"> — {{ selectedCollection.source.lastSyncSummary }}</span>
              </div>
              <div v-if="selectedCollection.source.lastSyncError" class="text-destructive">
                Last error: {{ selectedCollection.source.lastSyncError }}
              </div>
            </div>

            <p v-if="syncStatusMsg" class="text-xs text-emerald-600 dark:text-emerald-400">{{ syncStatusMsg }}</p>
            <p v-if="syncErrorMsg" class="text-xs text-destructive">{{ syncErrorMsg }}</p>

            <div>
              <Button size="sm" :disabled="saveSourceMutation.isPending.value" @click="saveSourceMutation.mutate()">
                {{ saveSourceMutation.isPending.value ? 'Saving…' : 'Save source settings' }}
              </Button>
            </div>
          </div>
        </details>
      </div>
    </div>

    <CollectionEditorModal
      v-model:open="collectionModalOpen"
      :collection="editingCollection"
      :saving="savingCollection"
      :error="collectionError"
      @save="onSaveCollection"
    />

    <DocumentViewerModal
      v-model:open="docModalOpen"
      :document="activeDoc"
      :is-new="docIsNew"
      :can-manage="selectedCollection?.canManage ?? false"
      :saving="savingDoc"
      :error="docError"
      @save="onSaveDoc"
      @delete="onDeleteDoc"
      @navigate-wikilink="navigateWikilink"
      @filter-tag="filterByTag"
    />
  </div>
</template>
