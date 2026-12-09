<script setup lang="ts">
import { Download, ExternalLink, Maximize2, Minus, Plus, X } from '@lucide/vue'
import { computed, ref, useTemplateRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogClose, DialogContent, DialogDescription, DialogTitle } from '@/shared/ui/dialog'

/**
 * A full-size look at an image. Fits the screen first; zoom in to read the detail and drag (or scroll,
 * or pinch on a phone) to move around. Escape, the backdrop or Close shut it.
 * `title` and `label` are the shared-file words (the file's name and where it came from); without them,
 * the viewer draws a message image as it always has.
 */
const props = defineProps<{ src: string; alt: string; title?: string; label?: string; downloadUrl?: string }>()
const open = defineModel<boolean>('open', { required: true })

const ZOOMS = [1, 1.5, 2, 3, 4]
const level = ref(0)
const zoom = computed(() => ZOOMS[level.value]!)
const host = computed(() => {
  try {
    return new URL(props.src, location.href).host
  } catch {
    return ''
  }
})
const heading = computed(() => props.title ?? (props.alt || 'Image'))
const description = computed(() => props.label ?? (host.value ? `From ${host.value}` : 'From this message'))
watch(open, (o) => o && (level.value = 0))

const scroller = useTemplateRef<HTMLElement>('scroller')
let drag: { x: number; y: number; left: number; top: number } | null = null
function onPointerDown(e: PointerEvent) {
  if (e.pointerType !== 'mouse' || level.value === 0 || !scroller.value) return
  drag = { x: e.clientX, y: e.clientY, left: scroller.value.scrollLeft, top: scroller.value.scrollTop }
  scroller.value.setPointerCapture(e.pointerId)
}
function onPointerMove(e: PointerEvent) {
  if (!drag || !scroller.value) return
  scroller.value.scrollLeft = drag.left - (e.clientX - drag.x)
  scroller.value.scrollTop = drag.top - (e.clientY - drag.y)
}
function onPointerUp() {
  drag = null
}
/** A tap on the picture toggles between fitting the screen and 2x. */
function toggleZoom() {
  level.value = level.value === 0 ? 2 : 0
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent
      :show-close-button="false"
      class="flex h-[calc(100dvh-1rem)] max-w-[calc(100vw-1rem)] flex-col gap-0 overflow-hidden rounded-2xl p-0 sm:h-[90dvh] sm:max-w-[min(94vw,80rem)]"
    >
      <header class="flex items-center gap-1 border-b px-3 py-2">
        <div class="flex min-w-0 flex-1 flex-col">
          <DialogTitle class="truncate text-sm font-semibold">{{ heading }}</DialogTitle>
          <DialogDescription class="truncate text-xs text-muted-foreground">{{ description }}</DialogDescription>
        </div>
        <Button variant="ghost" size="icon" aria-label="Zoom out" :disabled="level === 0" @click="level--"><Minus /></Button>
        <Button variant="ghost" size="icon" aria-label="Zoom in" :disabled="level === ZOOMS.length - 1" @click="level++"><Plus /></Button>
        <Button variant="ghost" size="icon" aria-label="Fit to screen" :disabled="level === 0" class="max-[380px]:hidden" @click="level = 0"><Maximize2 /></Button>
        <Button v-if="downloadUrl" variant="ghost" size="icon" as="a" :href="downloadUrl" :download="title" aria-label="Download"><Download /></Button>
        <Button v-if="!src.startsWith('blob:')" variant="ghost" size="icon" as="a" :href="src" target="_blank" rel="noopener noreferrer" aria-label="Open in new tab"><ExternalLink /></Button>
        <DialogClose as-child>
          <Button variant="ghost" size="icon" aria-label="Close"><X /></Button>
        </DialogClose>
      </header>
      <div
        ref="scroller"
        class="viewer-stage grid min-h-0 flex-1 place-items-center overflow-auto bg-muted"
        :class="level > 0 ? 'cursor-grab active:cursor-grabbing' : ''"
        @pointerdown="onPointerDown"
        @pointermove="onPointerMove"
        @pointerup="onPointerUp"
        @pointercancel="onPointerUp"
      >
        <img
          :src="src"
          :alt="alt"
          referrerpolicy="no-referrer"
          draggable="false"
          :class="[
            level === 0 ? 'max-h-full max-w-full cursor-zoom-in object-contain' : 'max-w-none cursor-zoom-out',
            src.startsWith('blob:') ? 'bg-canvas' : '',
          ]"
          :style="level === 0 ? undefined : { width: `${zoom * 100}%` }"
          @click="toggleZoom"
        >
      </div>
    </DialogContent>
  </Dialog>
</template>

<style scoped>
/* Pinch-zoom and pan stay with the browser on touch screens. */
.viewer-stage { touch-action: pan-x pan-y pinch-zoom; }
</style>
