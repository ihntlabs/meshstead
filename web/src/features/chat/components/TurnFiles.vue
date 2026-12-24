<script setup lang="ts">
import { BookOpen, ExternalLink, Globe, Monitor } from '@lucide/vue'
import { computed, defineAsyncComponent, ref } from 'vue'
import { ApiError } from '@/shared/api/client'
import { getDocumentContent } from '@/features/knowledge/api'
import DocumentViewerModal from '@/features/knowledge/components/DocumentViewerModal.vue'
import type { KnowledgeDocumentDetail } from '@/features/knowledge/types'
import { artifactUrl } from '../api'
import type { FilePartData, KnowledgeCitationPartData, PreviewPartData, PreviewTarget, TurnPart } from '../types'
import { Button } from '@/shared/ui/button'
import { parseUiCardPart } from './cards/parseUiCard'
import type { UiCardPartData } from './cards/types'
import FileTextPreview from './FileTextPreview.vue'
import ImageViewer from './ImageViewer.vue'
import { parseMcpAppPart } from './mcp-apps/parseMcpApp'
import type { McpAppPartData } from './mcp-apps/types'

/**
 * The files a turn shared, drawn under its answer. A well-formed version 1 file or preview part draws by its
 * display kind; anything else is the part's own summary (the versioning fallback).
 */
const props = withDefaults(defineProps<{ threadId: string; parts: TurnPart[]; previewEnabled?: boolean; supersededCardIds?: ReadonlySet<string> }>(), {
  previewEnabled: false,
  supersededCardIds: undefined,
})

const emit = defineEmits<{ openPreview: [target: PreviewTarget, newTab: boolean]; actionPrompt: [text: string, autoSend: boolean] }>()

const UiCardPart = defineAsyncComponent(() => import('./cards/UiCardPart.vue'))
const McpAppPart = defineAsyncComponent(() => import('./mcp-apps/McpAppPart.vue'))

/** The file part's data: kind `file`, version 1, every field present. Null for anything else. */
function fileData(part: TurnPart): FilePartData | null {
  const inner = part.part
  if (inner.kind !== 'file' || inner.kindVersion !== 1 || typeof inner.data !== 'object' || inner.data === null) return null
  const d = inner.data as Record<string, unknown>
  const prov = d.provenance as Record<string, unknown> | null
  if (
    typeof d.artifactId !== 'string' ||
    typeof d.title !== 'string' ||
    typeof d.mediaType !== 'string' ||
    typeof d.size !== 'number' ||
    typeof d.sha256 !== 'string' ||
    typeof d.source !== 'boolean' ||
    (d.display !== 'image' && d.display !== 'text' && d.display !== 'download') ||
    typeof prov !== 'object' ||
    prov === null ||
    typeof prov.class !== 'string' ||
    typeof prov.by !== 'string' ||
    typeof prov.label !== 'string' ||
    (prov.tool !== null && typeof prov.tool !== 'string')
  ) {
    return null
  }
  return d as unknown as FilePartData
}

/** The preview part's data: kind `preview`, version 1. Null for anything else. */
function previewData(part: TurnPart): PreviewPartData | null {
  const inner = part.part
  if (inner.kind !== 'preview' || inner.kindVersion !== 1 || typeof inner.data !== 'object' || inner.data === null) return null
  const d = inner.data as Record<string, unknown>
  if (
    typeof d.agent !== 'string' || !d.agent ||
    typeof d.port !== 'number' || !Number.isInteger(d.port) || d.port < 1 || d.port > 65535 || d.port === 3128 ||
    typeof d.path !== 'string' || !d.path.startsWith('/') ||
    typeof d.title !== 'string' || !d.title
  ) {
    return null
  }
  return d as unknown as PreviewPartData
}

/** A knowledge citation part's data: kind `knowledge-citation`, version 1. Null for anything else. */
function citationData(part: TurnPart): KnowledgeCitationPartData | null {
  const inner = part.part
  if (inner.kind !== 'knowledge-citation' || inner.kindVersion !== 1 || typeof inner.data !== 'object' || inner.data === null) return null
  const d = inner.data as Record<string, unknown>
  if (
    typeof d.collectionId !== 'string' || !d.collectionId ||
    typeof d.collectionSlug !== 'string' || !d.collectionSlug ||
    typeof d.collectionName !== 'string' || !d.collectionName ||
    typeof d.path !== 'string' || !d.path ||
    typeof d.title !== 'string' || !d.title
  ) {
    return null
  }
  return d as unknown as KnowledgeCitationPartData
}

function openPreviewCard(data: PreviewPartData, newTab: boolean) {
  emit('openPreview', { agent: data.agent, port: data.port, path: data.path, title: data.title }, newTab)
}

/** A file's size in the words a person uses (the C# FileSizes.Text): bytes, whole KB, or MB with one decimal. */
function fileSize(bytes: number): string {
  if (bytes < 1_024) return `${bytes} bytes`
  if (bytes < 1_048_576) return `${Math.floor(bytes / 1_024)} KB`
  return `${(bytes / 1_048_576).toFixed(1)} MB`
}

type Item =
  | { key: string; view: 'summary'; summary: string }
  | { key: string; view: 'preview'; data: PreviewPartData }
  | { key: string; view: 'ui-card'; data: UiCardPartData; superseded: boolean }
  | { key: string; view: 'mcp-app'; partId: string; data: McpAppPartData }
  | { key: string; view: FilePartData['display']; data: FilePartData }

const citations = computed<KnowledgeCitationPartData[]>(() => {
  const seen = new Set<string>()
  const result: KnowledgeCitationPartData[] = []
  for (const p of props.parts) {
    const c = citationData(p)
    if (!c) continue
    const key = `${c.collectionId}|${c.path}|${c.headingPath ?? ''}`.toLowerCase()
    if (seen.has(key)) continue
    seen.add(key)
    result.push(c)
  }
  return result
})

const items = computed<Item[]>(() => {
  const nonCitation = props.parts.filter((p) => !citationData(p))
  const parsedCards: (UiCardPartData | null)[] = []
  const latestIndexByCardKey = new Map<string, number>()

  for (let i = 0; i < nonCitation.length; i++) {
    const card = parseUiCardPart(nonCitation[i]!)
    parsedCards.push(card)
    if (card?.cardKey) latestIndexByCardKey.set(card.cardKey, i)
  }

  return nonCitation.map((p, i) => {
    const card = parsedCards[i]
    if (card) {
      const supersededLocally = Boolean(card.cardKey && latestIndexByCardKey.get(card.cardKey) !== i)
      const supersededGlobally = Boolean(props.supersededCardIds?.has(p.part.partId))
      return {
        key: p.part.partId,
        view: 'ui-card' as const,
        data: card,
        superseded: supersededLocally || supersededGlobally,
      }
    }
    const app = parseMcpAppPart(p)
    if (app) return { key: p.part.partId, view: 'mcp-app' as const, partId: p.part.partId, data: app }
    const pv = previewData(p)
    if (pv) return { key: p.part.partId, view: 'preview' as const, data: pv }
    const data = fileData(p)
    return data ? { key: p.part.partId, view: data.display, data } : { key: p.part.partId, view: 'summary' as const, summary: p.part.summary }
  })
})

const citationModalOpen = ref(false)
const citationDoc = ref<KnowledgeDocumentDetail | null>(null)
const citationError = ref<string | null>(null)
const citationLoading = ref(false)

async function openCitation(c: KnowledgeCitationPartData) {
  citationError.value = null
  citationLoading.value = true
  try {
    citationDoc.value = await getDocumentContent(c.collectionId, c.path)
    citationModalOpen.value = true
  } catch (err) {
    citationError.value = err instanceof ApiError ? err.message : 'Unable to load cited document.'
  } finally {
    citationLoading.value = false
  }
}

async function navigateCitationWikilink(target: string) {
  if (!citationDoc.value) return
  const normalized = target.endsWith('.md') ? target : `${target}.md`
  try {
    citationDoc.value = await getDocumentContent(citationDoc.value.collectionId, normalized)
    citationError.value = null
  } catch (err) {
    citationError.value = err instanceof ApiError ? err.message : `Unable to open "${target}".`
  }
}

const viewing = ref<FilePartData | null>(null)
const viewerOpen = ref(false)
function openViewer(data: FilePartData) {
  viewing.value = data
  viewerOpen.value = true
}
const viewingUrl = computed(() => (viewing.value ? artifactUrl(props.threadId, viewing.value.artifactId) : ''))
</script>

<template>
  <div class="flex flex-col gap-2.5">
    <template v-for="item in items" :key="item.key">
      <div v-if="item.view === 'image'" class="flex flex-col gap-1">
        <Button
          variant="ghost"
          size="sm"
          class="h-auto pointer-coarse:h-auto w-fit max-w-full p-0"
          :aria-label="`View ${item.data.title}`"
          @click="openViewer(item.data)"
        >
          <img
            :src="artifactUrl(threadId, item.data.artifactId)"
            :alt="item.data.title"
            referrerpolicy="no-referrer"
            loading="lazy"
            class="block max-h-80 max-w-full rounded-xl"
          />
        </Button>
        <p class="text-xs text-muted-foreground">{{ item.data.provenance.label }}</p>
      </div>
      <FileTextPreview
        v-else-if="item.view === 'text'"
        :url="artifactUrl(threadId, item.data.artifactId)"
        :title="item.data.title"
        :label="item.data.provenance.label"
      />
      <div
        v-else-if="item.view === 'download'"
        class="flex flex-wrap items-baseline gap-x-2 gap-y-0.5 rounded-xl border bg-card px-3 py-2.5 text-card-foreground"
      >
        <span class="text-sm font-medium break-words">{{ item.data.title }}</span>
        <span class="text-xs text-muted-foreground tabular-nums">{{ fileSize(item.data.size) }}</span>
        <span class="text-xs text-muted-foreground">{{ item.data.provenance.label }}</span>
        <a :href="artifactUrl(threadId, item.data.artifactId)" :download="item.data.title" class="text-sm font-medium underline underline-offset-2">Download</a>
      </div>
      <div
        v-else-if="item.view === 'preview'"
        data-preview-card
        class="flex flex-wrap items-center justify-between gap-2 rounded-xl border bg-card px-3 py-2.5 text-card-foreground"
      >
        <div class="flex min-w-0 items-center gap-2">
          <Monitor v-if="item.data.port === 6080 && item.data.path.startsWith('/vnc.html')" class="size-4 shrink-0 text-primary" />
          <Globe v-else class="size-4 shrink-0 text-primary" />
          <div class="flex min-w-0 flex-wrap items-baseline gap-x-2">
            <span class="truncate text-sm font-medium">{{ item.data.title }}</span>
            <span v-if="item.data.port === 6080 && item.data.path.startsWith('/vnc.html')" class="rounded-full bg-muted px-2 py-0.5 text-xs text-muted-foreground">Agent screen</span>
            <span v-else class="rounded-full bg-muted px-2 py-0.5 font-mono text-xs text-muted-foreground tabular-nums">:{{ item.data.port }}{{ item.data.path !== '/' ? item.data.path : '' }}</span>
          </div>
        </div>
        <div class="flex shrink-0 items-center gap-1">
          <Button
            v-if="previewEnabled && item.data.port === 6080 && item.data.path.startsWith('/vnc.html')"
            variant="outline"
            size="sm"
            class="pointer-coarse:min-h-11"
            data-open-screen-card
            @click="openPreviewCard(item.data, false)"
          >
            Agent screen
          </Button>
          <Button
            v-else-if="previewEnabled"
            variant="default"
            size="sm"
            class="pointer-coarse:min-h-11 font-medium"
            data-open-preview
            @click="openPreviewCard(item.data, false)"
          >
            <Globe class="size-3.5" />
            <span>Live Preview</span>
          </Button>
          <Button
            v-if="previewEnabled"
            variant="ghost"
            size="icon"
            class="size-8 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
            aria-label="Open preview in new tab"
            data-open-preview-tab
            @click="openPreviewCard(item.data, true)"
          >
            <ExternalLink class="size-3.5" />
          </Button>
          <span v-else class="text-xs text-muted-foreground">Preview off</span>
        </div>
      </div>
      <UiCardPart
        v-else-if="item.view === 'ui-card'"
        :data="item.data"
        :superseded="item.superseded"
        @action-prompt="(text, autoSend) => emit('actionPrompt', text, autoSend)"
      />
      <McpAppPart
        v-else-if="item.view === 'mcp-app'"
        :thread-id="threadId"
        :part-id="item.partId"
        :data="item.data"
        @action-prompt="(text, autoSend) => emit('actionPrompt', text, autoSend)"
      />
      <p v-else-if="item.view === 'summary'" class="text-sm text-muted-foreground break-words">{{ item.summary }}</p>
    </template>

    <div v-if="citations.length > 0" data-knowledge-citations class="flex flex-wrap items-center gap-1.5 pt-0.5">
      <span class="text-xs font-medium text-muted-foreground">Sources:</span>
      <button
        v-for="c in citations"
        :key="`${c.collectionId}:${c.path}:${c.headingPath ?? ''}`"
        type="button"
        :disabled="citationLoading"
        data-citation-pill
        class="inline-flex max-w-full cursor-pointer items-center gap-1.5 rounded-full border bg-muted/40 px-2.5 py-0.5 text-xs text-foreground transition-colors hover:bg-muted"
        @click="openCitation(c)"
      >
        <BookOpen class="size-3 shrink-0 text-muted-foreground" />
        <span class="truncate font-medium">{{ c.title }}</span>
        <span v-if="c.headingPath" class="truncate text-muted-foreground">§ {{ c.headingPath }}</span>
        <span class="shrink-0 text-[11px] text-muted-foreground">· {{ c.collectionName }}</span>
      </button>
    </div>
    <p v-if="citationError" class="text-xs text-destructive">{{ citationError }}</p>

    <ImageViewer
      v-if="viewing"
      v-model:open="viewerOpen"
      :src="viewingUrl"
      :alt="viewing.title"
      :title="viewing.title"
      :label="viewing.provenance.label"
      :download-url="viewingUrl"
    />
    <DocumentViewerModal
      v-model:open="citationModalOpen"
      :document="citationDoc"
      :is-new="false"
      :can-manage="false"
      :error="citationError"
      @navigate-wikilink="navigateCitationWikilink"
    />
  </div>
</template>
