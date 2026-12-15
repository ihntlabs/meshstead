<script setup lang="ts">
import BrandMark from './BrandMark.vue'

withDefaults(defineProps<{ wide?: boolean }>(), { wide: false })
</script>

<template>
  <main class="auth-field relative flex min-h-dvh items-center px-4 py-10 sm:px-8">
    <div
      class="auth-stack relative mx-auto flex w-full flex-col gap-8 sm:rounded-4xl sm:border sm:bg-card/85 sm:p-10 sm:shadow-lift sm:backdrop-blur-sm"
      :class="wide ? 'max-w-2xl' : 'max-w-[26rem]'"
    >
      <div class="flex items-center gap-3">
        <BrandMark :size="52" />
        <span class="font-serif text-2xl font-semibold tracking-[-0.01em]">Meshstead</span>
      </div>
      <slot />
    </div>
  </main>
</template>

<style scoped>
/* A quiet mesh of dots behind the page, fading out toward the bottom. */
.auth-field::before {
  content: '';
  position: absolute;
  inset: 0;
  pointer-events: none;
  background-image: radial-gradient(circle, color-mix(in oklab, var(--primary) 22%, transparent) 1.3px, transparent 1.8px);
  background-size: 24px 24px;
  mask-image: radial-gradient(ellipse 90% 70% at 50% 0%, black 0%, transparent 75%);
}

/* One arrival: the mark draws itself, then the words and the way in follow, one after another. */
.auth-stack > :deep(:nth-child(2) > *) {
  animation: rise-in var(--motion-slow) var(--ease-settle) both;
  animation-delay: 180ms;
}
.auth-stack > :deep(:nth-child(2) > :nth-child(2)) { animation-delay: 280ms; }
.auth-stack > :deep(:nth-child(2) > :nth-child(n + 3)) { animation-delay: 380ms; }
</style>
