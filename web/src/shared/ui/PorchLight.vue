<script setup lang="ts">
import { onMounted, ref } from 'vue'

/**
 * The porch light: Porchlight's one bold element. A wall lantern that switches on once when it
 * first appears, and breathes while `answering` (an agent is replying). Decorative only.
 */
const props = withDefaults(defineProps<{ size?: number; answering?: boolean; startLit?: boolean }>(), { size: 64 })
const lit = ref(props.startLit)
onMounted(() => {
  if (!lit.value) setTimeout(() => (lit.value = true), 220)
})
</script>

<template>
  <span class="porch-light" :class="{ 'is-lit': lit, 'is-answering': answering }" :style="{ '--size': `${size}px` }" aria-hidden="true">
    <span class="glow" />
    <svg viewBox="0 0 48 64" :width="size * 0.75" :height="size">
      <!-- wall plate -->
      <rect x="1" y="14" width="6" height="26" rx="2" class="metal" />
      <!-- bracket arm curling up to the lantern -->
      <path d="M7 30 H14 Q20 30 20 24 V20" class="arm" />
      <!-- finial and roof -->
      <circle cx="31" cy="5" r="2.2" class="metal" />
      <path d="M31 7 L44 17 H18 Z" class="metal" />
      <!-- glass chamber -->
      <rect x="20" y="17" width="22" height="30" rx="2" class="glass" />
      <!-- mullions -->
      <path d="M31 17 V47 M20 32 H42" class="mullion" />
      <!-- flame / bulb -->
      <ellipse cx="31" cy="32" rx="4.2" ry="5.6" class="bulb" />
      <!-- base -->
      <path d="M18 47 H44 L40 53 H22 Z" class="metal" />
      <circle cx="31" cy="57" r="2" class="metal" />
    </svg>
  </span>
</template>

<style scoped>
.porch-light {
  position: relative;
  display: inline-grid;
  place-items: center;
  width: calc(var(--size) * 0.75);
  height: var(--size);
}
.glow {
  position: absolute;
  left: 50%;
  top: 50%;
  width: calc(var(--size) * 3.2);
  height: calc(var(--size) * 3.2);
  translate: -40% -50%;
  border-radius: 50%;
  background: radial-gradient(
    circle,
    color-mix(in oklab, var(--glow) 100%, transparent) 0%,
    color-mix(in oklab, var(--glow) 45%, transparent) 22%,
    color-mix(in oklab, var(--glow) 12%, transparent) 45%,
    transparent 70%
  );
  opacity: 0;
  scale: 0.5;
  transition: opacity 1100ms ease-out, scale 1100ms cubic-bezier(0.2, 0.8, 0.2, 1);
  pointer-events: none;
}
svg { position: relative; overflow: visible; }
.metal { fill: var(--foreground); }
.arm { fill: none; stroke: var(--foreground); stroke-width: 3; stroke-linecap: round; }
.glass { fill: var(--card); stroke: var(--foreground); stroke-width: 2.5; transition: fill 700ms ease-out; }
.mullion { stroke: var(--foreground); stroke-width: 1.5; opacity: 0.55; }
.bulb { fill: var(--border); transition: fill 500ms ease-out 150ms; }
.is-lit .glow { opacity: 1; scale: 1; }
.is-lit .glass { fill: color-mix(in oklab, var(--primary) 28%, var(--card)); }
.is-lit .bulb { fill: var(--primary); }
.is-answering .glow { animation: breathe 2.6s ease-in-out infinite; }
@keyframes breathe {
  0%, 100% { opacity: 0.6; scale: 0.92; }
  50% { opacity: 1; scale: 1.04; }
}
</style>
