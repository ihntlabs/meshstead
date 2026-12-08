<script setup lang="ts">
import { onMounted, onUnmounted } from 'vue'
import { useRouter } from 'vue-router'
import { useChat } from '@/features/chat/store'
import { Toaster } from '@/shared/ui/sonner'
import 'vue-sonner/style.css'

const router = useRouter()
const chat = useChat()
onMounted(() => chat.setAlertNavigator((path) => void router.push(path)))
onUnmounted(() => chat.setAlertNavigator(null))
</script>

<template>
  <RouterView />
  <Toaster position="top-center" />
</template>
