<script setup lang="ts">
import { Toaster } from '@/shared/ui/sonner'
import 'vue-sonner/style.css'
</script>

<template>
  <RouterView />
  <Toaster position="top-center" rich-colors />
</template>
