<script setup lang="ts">
import { AlertCircle, AlertTriangle, CheckCircle2, Circle, Clock, Info } from '@lucide/vue'
import { computed, inject } from 'vue'
import { routerKey } from 'vue-router'
import { isInternalSpaPath, renderMarkdown } from '@/shared/lib/markdown'
import { cn } from '@/shared/lib/utils'
import type { UiCardBlock, UiCardTone } from './types'

const props = defineProps<{
  block: UiCardBlock
}>()

const router = inject(routerKey, null)

const renderedMarkdown = computed(() =>
  props.block.type === 'text' ? renderMarkdown(props.block.markdown) : '',
)

function onProseClick(e: MouseEvent) {
  const target = e.target as HTMLElement | null
  const internalLink = target?.closest<HTMLAnchorElement>('a[data-internal-href]')
  if (
    internalLink
    && e.button === 0
    && !e.metaKey
    && !e.ctrlKey
    && !e.shiftKey
    && !e.altKey
  ) {
    const href = internalLink.dataset.internalHref
    if (href && isInternalSpaPath(href)) {
      e.preventDefault()
      void router?.push(href)
    }
  }
}

function toneTextClass(tone?: UiCardTone): string {
  switch (tone) {
    case 'info':
      return 'text-status-info'
    case 'success':
      return 'text-status-success'
    case 'warning':
      return 'text-status-warning'
    case 'danger':
      return 'text-destructive'
    default:
      return 'text-muted-foreground'
  }
}

function toneBadgeClass(tone?: UiCardTone): string {
  switch (tone) {
    case 'info':
      return 'border-status-info/30 bg-status-info/10 text-status-info'
    case 'success':
      return 'border-status-success/30 bg-status-success/10 text-status-success'
    case 'warning':
      return 'border-status-warning/30 bg-status-warning/10 text-status-warning'
    case 'danger':
      return 'border-destructive/30 bg-destructive/10 text-destructive'
    default:
      return 'border-border bg-muted text-muted-foreground'
  }
}

function calloutClass(tone?: UiCardTone): string {
  switch (tone) {
    case 'info':
      return 'border-status-info/35 bg-status-info/10 text-foreground'
    case 'success':
      return 'border-status-success/35 bg-status-success/10 text-foreground'
    case 'warning':
      return 'border-status-warning/35 bg-status-warning/10 text-foreground'
    case 'danger':
      return 'border-destructive/35 bg-destructive/10 text-foreground'
    default:
      return 'border-border bg-muted/60 text-foreground'
  }
}
</script>

<template>
  <div v-if="block.type === 'metrics'" data-card-block="metrics" class="grid grid-cols-1 gap-2 sm:grid-cols-2 md:grid-cols-3">
    <div
      v-for="(item, idx) in block.items"
      :key="idx"
      class="flex flex-col gap-0.5 rounded-lg border border-border/70 bg-muted/35 px-3 py-2"
    >
      <span class="text-xs font-medium text-muted-foreground">{{ item.label }}</span>
      <span class="text-lg font-semibold leading-tight text-card-foreground tabular-nums break-words">{{ item.value }}</span>
      <span v-if="item.delta" :class="cn('text-xs font-medium tabular-nums', toneTextClass(item.tone))">
        {{ item.delta }}
      </span>
    </div>
  </div>

  <dl v-else-if="block.type === 'key_value'" data-card-block="key_value" class="divide-y divide-border/60 rounded-lg border border-border/70 bg-muted/20 px-3">
    <div
      v-for="(item, idx) in block.items"
      :key="idx"
      class="flex flex-col gap-0.5 py-2 sm:flex-row sm:items-baseline sm:justify-between sm:gap-4"
    >
      <dt class="shrink-0 text-xs font-medium text-muted-foreground">{{ item.label }}</dt>
      <dd :class="cn('min-w-0 text-sm text-card-foreground break-words sm:text-right', item.mono && 'font-mono text-xs')">
        {{ item.value }}
      </dd>
    </div>
  </dl>

  <div v-else-if="block.type === 'table'" data-card-block="table" class="w-full overflow-x-auto rounded-lg border border-border">
    <table class="w-full min-w-max border-collapse text-left text-sm">
      <thead class="bg-muted/50">
        <tr>
          <th
            v-for="(col, cIdx) in block.columns"
            :key="cIdx"
            scope="col"
            class="border-b border-border px-3 py-2 text-xs font-semibold whitespace-nowrap text-muted-foreground"
          >
            {{ col }}
          </th>
        </tr>
      </thead>
      <tbody class="divide-y divide-border/60">
        <tr v-for="(row, rIdx) in block.rows" :key="rIdx" class="even:bg-muted/20">
          <td
            v-for="(_, cIdx) in block.columns"
            :key="cIdx"
            class="px-3 py-2 align-top text-card-foreground"
          >
            {{ row[cIdx] ?? '' }}
          </td>
        </tr>
      </tbody>
    </table>
  </div>

  <ul v-else-if="block.type === 'list'" data-card-block="list" class="divide-y divide-border/60 rounded-lg border border-border/70 bg-muted/20">
    <li v-for="(item, idx) in block.items" :key="idx" class="flex items-start gap-2.5 px-3 py-2">
      <span v-if="item.status" class="mt-0.5 shrink-0" :aria-label="item.status">
        <CheckCircle2 v-if="item.status === 'done'" class="size-4 text-status-success" />
        <Clock v-else-if="item.status === 'in_progress'" class="size-4 text-status-info" />
        <AlertCircle v-else-if="item.status === 'error'" class="size-4 text-destructive" />
        <Circle v-else class="size-4 text-muted-foreground" />
      </span>
      <div class="min-w-0 flex-1">
        <div class="flex flex-wrap items-center gap-1.5">
          <span class="text-sm font-medium text-card-foreground break-words">{{ item.title }}</span>
          <span
            v-if="item.badge"
            :class="cn('inline-flex items-center rounded-pill border px-2 py-0.5 text-[11px] font-medium', toneBadgeClass(item.tone))"
          >
            {{ item.badge }}
          </span>
        </div>
        <p v-if="item.detail" class="mt-0.5 text-xs text-muted-foreground break-words">{{ item.detail }}</p>
      </div>
    </li>
  </ul>

  <div
    v-else-if="block.type === 'callout'"
    data-card-block="callout"
    role="note"
    :class="cn('flex items-start gap-2 rounded-lg border px-3 py-2 text-sm', calloutClass(block.tone))"
  >
    <AlertCircle v-if="block.tone === 'danger'" class="mt-0.5 size-4 shrink-0 text-destructive" />
    <AlertTriangle v-else-if="block.tone === 'warning'" class="mt-0.5 size-4 shrink-0 text-status-warning" />
    <CheckCircle2 v-else-if="block.tone === 'success'" class="mt-0.5 size-4 shrink-0 text-status-success" />
    <Info v-else :class="cn('mt-0.5 size-4 shrink-0', toneTextClass(block.tone))" />
    <p class="min-w-0 flex-1 break-words">{{ block.text }}</p>
  </div>

  <!-- Sanitized via renderMarkdown (markdown-it with html:false + DOMPurify). -->
  <!-- eslint-disable-next-line vue/no-v-html -->
  <div v-else-if="block.type === 'text'" data-card-block="text" class="message-prose text-sm text-card-foreground" @click="onProseClick" v-html="renderedMarkdown" />
</template>
