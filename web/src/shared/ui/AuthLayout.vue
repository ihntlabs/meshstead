<script setup lang="ts">
import BrandMark from './BrandMark.vue'
</script>

<template>
  <main class="auth-field relative flex min-h-dvh items-center px-4 py-10 sm:px-8">
    <div class="relative mx-auto flex w-full max-w-[26rem] flex-col gap-8 sm:rounded-[2rem] sm:border sm:bg-card/85 sm:p-10 sm:shadow-lift sm:backdrop-blur-sm">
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
</style>
