<script setup lang="ts">
import { Sparkles } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Skeleton } from '@/shared/ui/skeleton'
import { getDocumentChunks, reembedDocument } from '../api'
import type { KnowledgeChunkStatus } from '../types'

const props = defineProps<{
  collectionId: string
  path: string
  canManage: boolean
  embeddingsEnabled?: boolean
}>()

const queryClient = useQueryClient()
const reembedNotice = ref<string | null>(null)
const reembedError = ref<string | null>(null)

const chunksQuery = useQuery({
  queryKey: computed(() => keys.knowledge.documentChunks(props.collectionId, props.path)),
  queryFn: () => getDocumentChunks(props.collectionId, props.path),
  enabled: computed(() => !!props.collectionId && !!props.path),
})

const chunksData = computed(() => chunksQuery.data.value ?? null)
const missingChunks = computed(() => {
  const data = chunksData.value
  if (!data) return 0
  return Math.max(0, data.totalChunks - data.embeddedChunks - data.staleChunks)
})
const canReembed = computed(() =>
  props.embeddingsEnabled !== false && Boolean(chunksData.value?.embeddingsConfigured),
)
const reembedDisabledReason = computed(() =>
  canReembed.value
    ? undefined
    : 'Configure an embedding model in Agents & Models → Capabilities to enable re-embedding.',
)

const reembedMutation = useMutation({
  mutationFn: () => reembedDocument(props.collectionId, props.path),
  onSuccess: async () => {
    reembedError.value = null
    reembedNotice.value = 'Queued document for re-embedding.'
    await queryClient.invalidateQueries({
      queryKey: keys.knowledge.documentChunks(props.collectionId, props.path),
    })
  },
  onError: (err) => {
    reembedNotice.value = null
    reembedError.value = err instanceof ApiError ? err.message : 'Failed to queue re-embedding.'
  },
})

const chunkStatusClass = (status: KnowledgeChunkStatus) => {
  if (status === 'embedded') return 'border-status-success/40 bg-status-success/15 text-status-success'
  if (status === 'stale') return 'border-status-warning/40 bg-status-warning/15 text-status-warning'
  return 'border-border bg-secondary text-secondary-foreground'
}

const chunkStatusLabel = (status: KnowledgeChunkStatus) => {
  if (status === 'embedded') return 'Embedded'
  if (status === 'stale') return 'Stale'
  return 'Missing'
}
</script>

<template>
  <div data-doc-chunks-panel class="grid gap-3">
    <div v-if="chunksQuery.isLoading.value" class="grid gap-2 rounded-xl border bg-card p-3" aria-busy="true">
      <Skeleton class="h-4 w-1/2" />
      <Skeleton class="h-16 w-full" />
      <Skeleton class="h-16 w-full" />
    </div>

    <p v-else-if="chunksQuery.error.value" role="alert" class="text-sm font-medium text-destructive">
      {{ chunksQuery.error.value instanceof ApiError ? chunksQuery.error.value.message : 'Failed to load document chunks.' }}
    </p>

    <template v-else-if="chunksData">
      <div class="flex flex-wrap items-center justify-between gap-2 rounded-xl border bg-muted/20 p-3">
        <div class="flex flex-wrap items-center gap-1.5 text-xs" data-chunks-summary>
          <Badge variant="outline">{{ chunksData.totalChunks }} chunks</Badge>
          <Badge class="border" :class="chunkStatusClass('embedded')">{{ chunksData.embeddedChunks }} embedded</Badge>
          <Badge v-if="chunksData.staleChunks > 0" class="border" :class="chunkStatusClass('stale')">{{ chunksData.staleChunks }} stale</Badge>
          <Badge v-if="missingChunks > 0" variant="secondary">{{ missingChunks }} missing</Badge>
          <span class="text-muted-foreground">
            {{ chunksData.embeddingsConfigured && chunksData.activeEmbeddingKey ? `Active: ${chunksData.activeEmbeddingKey}` : 'Embeddings not configured' }}
          </span>
        </div>

        <Button
          v-if="canManage"
          type="button"
          size="sm"
          variant="outline"
          class="min-h-8 shrink-0 pointer-coarse:min-h-11"
          data-reembed-document
          :disabled="!canReembed || reembedMutation.isPending.value"
          :title="reembedDisabledReason"
          @click="reembedMutation.mutate()"
        >
          <Sparkles class="mr-1.5 size-3.5" />
          {{ reembedMutation.isPending.value ? 'Queuing…' : 'Re-embed document' }}
        </Button>
      </div>

      <p v-if="reembedNotice" data-reembed-notice class="text-xs font-medium text-status-success">{{ reembedNotice }}</p>
      <p v-if="reembedError" role="alert" class="text-xs font-medium text-destructive">{{ reembedError }}</p>

      <div v-if="chunksData.chunks.length === 0" class="rounded-lg border border-dashed p-6 text-center text-sm text-muted-foreground">
        This document produced no searchable chunks.
      </div>

      <div v-else class="grid max-h-[50vh] gap-2.5 overflow-y-auto pr-1">
        <article
          v-for="chunk in chunksData.chunks"
          :key="chunk.id"
          data-chunk-card
          class="grid gap-1.5 rounded-xl border bg-card p-3 text-xs"
        >
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex min-w-0 flex-wrap items-center gap-1.5">
              <span class="font-mono font-semibold text-foreground">#{{ chunk.chunkIndex + 1 }}</span>
              <span v-if="chunk.headingPath" class="truncate text-muted-foreground">{{ chunk.headingPath }}</span>
            </div>
            <div class="flex shrink-0 flex-wrap items-center gap-1.5">
              <Badge class="border text-[10px]" :class="chunkStatusClass(chunk.status)">
                {{ chunkStatusLabel(chunk.status) }}
              </Badge>
              <span class="text-muted-foreground">{{ chunk.charCount }} chars</span>
              <span v-if="chunk.dimensions > 0" class="font-mono text-muted-foreground">{{ chunk.dimensions }}d</span>
            </div>
          </div>
          <p v-if="chunk.embeddingKey" class="truncate font-mono text-[11px] text-muted-foreground">
            {{ chunk.embeddingKey }}
          </p>
          <p class="rounded-lg bg-muted/20 p-2 font-mono text-xs leading-relaxed break-words whitespace-pre-wrap text-foreground">
            {{ chunk.text }}
          </p>
        </article>
      </div>
    </template>
  </div>
</template>
