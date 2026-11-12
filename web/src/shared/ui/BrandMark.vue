<script setup lang="ts">
/**
 * Meshstead's mark: a homestead gable drawn as a small mesh, with the hearth (honey) at its
 * heart, joined to every corner. The mesh draws itself in once. While `answering` (an agent is
 * replying) the hearth beats and its warmth travels out along each spoke in turn. Decorative only.
 */
withDefaults(defineProps<{ size?: number; answering?: boolean }>(), { size: 40 })

const nodes = [
  [24, 5],
  [7, 19.5],
  [41, 19.5],
  [7, 42],
  [41, 42],
] as const
const hearth = [24, 28] as const
</script>

<template>
  <span class="brand-mark" :class="{ 'is-answering': answering }" :style="{ '--size': `${size}px` }" aria-hidden="true">
    <svg viewBox="0 0 48 48" :width="size" :height="size">
      <circle :cx="hearth[0]" :cy="hearth[1]" r="11" class="halo" />
      <!-- spokes: the hearth reaches every corner -->
      <path
        v-for="([x, y], i) in nodes"
        :key="`s${i}`"
        :d="`M${hearth[0]} ${hearth[1]} L${x} ${y}`"
        class="spoke"
        :style="{ '--i': i }"
      />
      <!-- the house: roof, walls, floor -->
      <path d="M7 19.5 L24 5 L41 19.5 M7 19.5 L7 42 L41 42 L41 19.5" class="frame" />
      <circle v-for="([x, y], i) in nodes" :key="`n${i}`" :cx="x" :cy="y" r="3.6" class="node" />
      <circle :cx="hearth[0]" :cy="hearth[1]" r="5.2" class="hearth" />
    </svg>
  </span>
</template>

<style scoped>
.brand-mark {
  display: inline-grid;
  place-items: center;
  width: var(--size);
  height: var(--size);
  flex-shrink: 0;
}
svg { overflow: visible; }
.frame {
  fill: none;
  stroke: var(--primary);
  stroke-width: 2.6;
  stroke-linecap: round;
  stroke-linejoin: round;
  stroke-dasharray: 130;
  stroke-dashoffset: 130;
  animation: draw 900ms cubic-bezier(0.3, 0.7, 0.2, 1) 80ms forwards;
}
.spoke {
  stroke: var(--primary);
  stroke-width: 1.6;
  stroke-linecap: round;
  opacity: 0.55;
  stroke-dasharray: 26;
  stroke-dashoffset: 26;
  animation: draw 600ms ease-out calc(500ms + var(--i) * 70ms) forwards;
}
.node { fill: var(--primary); }
.hearth {
  fill: var(--hearth);
  transform-origin: 24px 28px;
}
.halo {
  fill: var(--hearth);
  opacity: 0;
  transform-origin: 24px 28px;
}
.is-answering .halo { animation: breathe 2.4s ease-in-out infinite; }
.is-answering .hearth { animation: beat 2.4s ease-in-out infinite; }
/* `draw` stays first in the list, so it isn't replayed when the warmth starts. */
.is-answering .spoke {
  animation:
    draw 600ms ease-out calc(500ms + var(--i) * 70ms) forwards,
    carry 2.4s ease-in-out calc(var(--i) * 140ms) infinite;
}
@keyframes draw { to { stroke-dashoffset: 0; } }
@keyframes beat {
  0%, 100% { scale: 1; }
  50% { scale: 1.18; }
}
@keyframes carry {
  0%, 100% { stroke: var(--primary); opacity: 0.55; }
  45% { stroke: var(--hearth); opacity: 1; }
}
@keyframes breathe {
  0%, 100% { opacity: 0; scale: 0.5; }
  50% { opacity: 0.35; scale: 1; }
}
</style>
