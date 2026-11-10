<script setup lang="ts">
import PorchLight from './PorchLight.vue'
</script>

<template>
  <main class="flex min-h-dvh items-center px-4 py-10 sm:px-8">
    <div class="mx-auto flex w-full max-w-[26rem] flex-col gap-8">
      <PorchLight />
      <slot />
    </div>
  </main>
</template>
