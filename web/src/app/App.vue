<script setup lang="ts">
import { useTitle } from '@vueuse/core'
import { useRoute } from 'vue-router'
import { Toaster } from '@/shared/ui/sonner'
import 'vue-sonner/style.css'

const route = useRoute()
useTitle(() => (route?.meta?.title ? `${route.meta.title} · Meshstead` : 'Meshstead'))
</script>

<template>
  <RouterView />
  <Toaster position="top-center" />
</template>
