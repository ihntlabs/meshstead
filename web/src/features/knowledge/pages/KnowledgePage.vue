<script setup lang="ts">
import { FolderSync, Globe, Plus, RefreshCw, Search, Sparkles, Trash2 } from '@lucide/vue'
import { computed, defineAsyncComponent, nextTick, shallowRef, useId, useTemplateRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Input } from '@/shared/ui/input'
import { RadioGroup, RadioGroupItem } from '@/shared/ui/radio-group'
import SecretInput from '@/shared/ui/SecretInput.vue'
import CollectionEditorModal from '../components/CollectionEditorModal.vue'
import DocumentViewerModal from '../components/DocumentViewerModal.vue'
import UploadDropzone from '../components/UploadDropzone.vue'
import { useKnowledge } from '../composables/useKnowledge'

const UrlClipperDialog = defineAsyncComponent(() => import('../components/UrlClipperDialog.vue'))

const fieldId = useId()
const syncSectionEl = useTemplateRef<HTMLDetailsElement>('syncSectionEl')
const confirmingDeleteCollection = shallowRef<{ id: string; name: string } | null>(null)
const deletingCollection = computed(() => deleteCollectionMutation.isPending.value)

async function confirmDeleteCollection() {
  if (!confirmingDeleteCollection.value) return
  try {
    await deleteCollectionMutation.mutateAsync(confirmingDeleteCollection.value.id)
    confirmingDeleteCollection.value = null
    toast.success('Collection deleted.')
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not delete collection.')
  }
}

const {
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
} = useKnowledge()

async function openSyncSection() {
  syncSectionOpen.value = true
  await nextTick()
  syncSectionEl.value?.scrollIntoView({ behavior: 'smooth', block: 'nearest' })
}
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
                data-delete-collection
                aria-label="Delete collection"
                title="Delete collection"
                :disabled="deleteCollectionMutation.isPending.value"
                @click="confirmingDeleteCollection = { id: selectedCollection.id, name: selectedCollection.name }"
              >
                <Trash2 class="size-3.5" aria-hidden="true" />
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
              <div v-if="selectedCollection.canManage" class="ml-auto flex shrink-0 flex-wrap items-center gap-2">
                <Button size="sm" variant="outline" class="min-h-9 pointer-coarse:min-h-11" data-clip-url-btn @click="openClipDialog">
                  <Globe class="mr-1.5 size-3.5" />
                  Clip URL
                </Button>
                <Button size="sm" variant="outline" class="min-h-9 pointer-coarse:min-h-11" @click="openNewDocument">
                  <Plus class="mr-1 size-3.5" />
                  New note
                </Button>
              </div>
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

            <RadioGroup v-model="sourceKind" aria-label="Collection source" class="flex flex-wrap gap-3 text-sm">
              <label :for="`${fieldId}-source-manual`" class="flex cursor-pointer items-center gap-2 rounded-lg border px-3 py-1.5">
                <RadioGroupItem :id="`${fieldId}-source-manual`" value="manual" />
                <span>Manual</span>
              </label>
              <label
                v-if="directorySyncEnabled || selectedCollection.source.kind === 'directory'"
                :for="`${fieldId}-source-directory`"
                class="flex cursor-pointer items-center gap-2 rounded-lg border px-3 py-1.5"
              >
                <RadioGroupItem :id="`${fieldId}-source-directory`" value="directory" />
                <span>Directory</span>
              </label>
              <label :for="`${fieldId}-source-git`" class="flex cursor-pointer items-center gap-2 rounded-lg border px-3 py-1.5">
                <RadioGroupItem :id="`${fieldId}-source-git`" value="git" />
                <span>Git</span>
              </label>
            </RadioGroup>

            <div v-if="sourceKind === 'directory'" class="grid gap-1.5">
              <label :for="`${fieldId}-dir`" class="text-sm font-medium">Directory path</label>
              <Input :id="`${fieldId}-dir`" v-model="directoryPath" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="/knowledge-sources/vault" />
            </div>

            <div v-if="sourceKind === 'git'" class="grid gap-3 sm:grid-cols-2">
              <div class="grid gap-1.5 sm:col-span-2">
                <label :for="`${fieldId}-git-url`" class="text-sm font-medium">Git repository URL</label>
                <Input :id="`${fieldId}-git-url`" v-model="gitRepoUrl" type="url" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="https://github.com/org/docs.git" />
              </div>
              <div class="grid gap-1.5">
                <label :for="`${fieldId}-git-branch`" class="text-sm font-medium">Branch</label>
                <Input :id="`${fieldId}-git-branch`" v-model="gitBranch" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="main" />
              </div>
              <div class="grid gap-1.5">
                <label :for="`${fieldId}-prefix`" class="text-sm font-medium">Path prefix (optional)</label>
                <Input :id="`${fieldId}-prefix`" v-model="pathPrefix" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="docs/" />
              </div>
              <div class="grid gap-1.5 sm:col-span-2">
                <label :for="`${fieldId}-token`" class="text-sm font-medium">
                  Auth token
                  <span v-if="selectedCollection.source.hasAuthToken" class="text-xs text-muted-foreground">
                    (saved: ****{{ selectedCollection.source.authTokenLast4 }})
                  </span>
                </label>
                <SecretInput
                  :id="`${fieldId}-token`"
                  v-model="authToken"
                  placeholder="Leave blank to keep existing"
                  show-label="Show auth token"
                  hide-label="Hide auth token"
                />
                <label v-if="selectedCollection.source.hasAuthToken" :for="`${fieldId}-clear-token`" class="flex cursor-pointer items-center gap-2 text-xs">
                  <Checkbox
                    :id="`${fieldId}-clear-token`"
                    :model-value="clearAuthToken"
                    @update:model-value="(v) => { clearAuthToken = v === true }"
                  />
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
                    <label :for="`${fieldId}-ignore`" class="text-sm font-medium">Ignore globs</label>
                    <Input :id="`${fieldId}-ignore`" v-model="ignoreGlobsText" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder=".obsidian/**, .trash/**, .git/**" />
                  </div>
                  <div class="grid gap-1.5">
                    <label :for="`${fieldId}-interval`" class="text-sm font-medium">Sync interval (min)</label>
                    <Input :id="`${fieldId}-interval`" v-model.number="syncIntervalMinutes" type="number" min="1" />
                  </div>
                  <div class="grid gap-1.5 sm:col-span-2">
                    <label :for="`${fieldId}-writeback`" class="text-sm font-medium">Inbox writeback subfolder (optional)</label>
                    <Input :id="`${fieldId}-writeback`" v-model="writebackSubfolder" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="Inbox" />
                  </div>
                  <label :for="`${fieldId}-rotate-webhook`" class="flex cursor-pointer items-center gap-2 self-end pb-2 text-xs">
                    <Checkbox
                      :id="`${fieldId}-rotate-webhook`"
                      :model-value="rotateWebhookSecret"
                      @update:model-value="(v) => { rotateWebhookSecret = v === true }"
                    />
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

            <div v-if="newWebhookSecret" class="rounded-lg border border-status-warning/40 bg-status-warning/10 p-3 text-xs">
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

            <p v-if="syncStatusMsg" class="text-xs text-status-success">{{ syncStatusMsg }}</p>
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
      :collection-id="selectedId"
      :document="activeDoc"
      :is-new="docIsNew"
      :can-manage="selectedCollection?.canManage ?? false"
      :embeddings-enabled="embeddingsEnabled"
      :saving="savingDoc"
      :error="docError"
      @save="onSaveDoc"
      @delete="onDeleteDoc"
      @navigate-wikilink="navigateWikilink"
      @filter-tag="filterByTag"
    />

    <UrlClipperDialog
      v-model:open="clipDialogOpen"
      :clipping="clippingUrl"
      :error="clipError"
      @clip="onClipUrl"
    />

    <ConfirmDialog
      :open="confirmingDeleteCollection !== null"
      :title="`Delete ${confirmingDeleteCollection?.name ?? 'collection'}?`"
      description="This permanently deletes the knowledge collection and all of its documents."
      confirm-label="Delete collection"
      confirming-label="Deleting…"
      confirm-test-id="confirm-delete-collection"
      :busy="deletingCollection"
      @update:open="(open) => { if (!open) confirmingDeleteCollection = null }"
      @confirm="confirmDeleteCollection"
    />
  </div>
</template>
