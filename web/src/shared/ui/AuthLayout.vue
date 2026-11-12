<script setup lang="ts">
import BrandMark from './BrandMark.vue'
</script>

<template>
  <main class="flex min-h-dvh items-center px-4 py-10 sm:px-8">
    <div class="mx-auto flex w-full max-w-[26rem] flex-col gap-8">
      <BrandMark :size="56" />
      <slot />
    </div>
  </main>
</template>
