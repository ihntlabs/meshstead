<script setup lang="ts">
import { Search, X } from '@lucide/vue'
import { useInfiniteQuery } from '@tanstack/vue-query'
import { refDebounced } from '@vueuse/core'
import { computed, nextTick, onMounted, ref, useTemplateRef } from 'vue'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import { getTrendingGifs, searchGifs } from '../api'
import type { GifItem } from '../types'

const emit = defineEmits<{
  select: [gif: GifItem]
  close: []
}>()

const query = ref('')
const debouncedQuery = refDebounced(query, 250)
const trimmedQuery = computed(() => debouncedQuery.value.trim())
const pickerEl = useTemplateRef<HTMLElement>('pickerEl')

const gifsQuery = useInfiniteQuery({
  queryKey: computed(() => ['gifs', 'picker', trimmedQuery.value] as const),
  queryFn: ({ pageParam }) =>
    trimmedQuery.value
      ? searchGifs(trimmedQuery.value, pageParam, 24)
      : getTrendingGifs(pageParam, 24),
  initialPageParam: 1,
  getNextPageParam: (lastPage) => (lastPage.hasNext ? lastPage.page + 1 : undefined),
})

const items = computed(() => gifsQuery.data.value?.pages.flatMap((p) => p.items) ?? [])
const hasNext = computed(() => Boolean(gifsQuery.hasNextPage.value))
const loading = computed(() => gifsQuery.isPending.value || gifsQuery.isFetchingNextPage.value)
const error = computed(() => (gifsQuery.isError.value ? 'Could not load GIFs right now.' : null))

onMounted(async () => {
  await nextTick()
  if (typeof window === 'undefined' || !window.matchMedia || window.matchMedia('(pointer: fine)').matches) {
    pickerEl.value?.querySelector('input')?.focus()
  }
})
</script>

<template>
  <div
    ref="pickerEl"
    class="rounded-xl border border-border bg-popover p-3 text-popover-foreground shadow-lg"
    role="dialog"
    aria-label="KLIPY GIF picker"
    @keydown.escape.stop="emit('close')"
  >
    <div class="mb-2 flex items-center gap-2">
      <div class="relative flex-1">
        <Search class="pointer-events-none absolute left-2.5 top-1/2 size-3.5 -translate-y-1/2 text-muted-foreground" />
        <Input
          v-model="query"
          type="search"
          placeholder="Search KLIPY GIFs…"
          class="h-8 pl-8 text-sm"
          aria-label="Search KLIPY GIFs"
        />
      </div>
      <Button
        type="button"
        variant="ghost"
        size="icon-sm"
        aria-label="Close GIF picker"
        @click="emit('close')"
      >
        <X class="size-4" />
      </Button>
    </div>

    <div class="max-h-64 overflow-y-auto pr-1">
      <p v-if="error" class="py-6 text-center text-xs text-destructive">{{ error }}</p>
      <p v-else-if="loading && items.length === 0" class="py-6 text-center text-xs text-muted-foreground">
        Loading GIFs…
      </p>
      <p v-else-if="items.length === 0" class="py-6 text-center text-xs text-muted-foreground">
        No GIFs found.
      </p>
      <div v-else class="grid grid-cols-3 gap-1.5 sm:grid-cols-4">
        <button
          v-for="gif in items"
          :key="gif.id"
          type="button"
          class="group relative aspect-square overflow-hidden rounded-lg border border-border/50 bg-muted/40 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
          :title="gif.title"
          @click="emit('select', gif)"
        >
          <img
            :src="gif.previewUrl"
            :alt="gif.title"
            loading="lazy"
            decoding="async"
            referrerpolicy="no-referrer"
            class="h-full w-full object-cover transition-transform duration-150 group-hover:scale-105"
          />
        </button>
      </div>
      <div v-if="hasNext && !loading" class="mt-2 flex justify-center">
        <Button type="button" variant="outline" size="sm" @click="gifsQuery.fetchNextPage()">
          Load more
        </Button>
      </div>
    </div>

    <div class="mt-2 flex items-center justify-between border-t border-border/60 pt-2 text-[11px] text-muted-foreground">
      <span>{{ query.trim() ? 'Search results' : 'Trending' }}</span>
      <span>Powered by KLIPY</span>
    </div>
  </div>
</template>
