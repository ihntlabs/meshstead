<script setup lang="ts">
import { onMounted, provide, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { useChat } from '@/features/chat/store'
import { cn } from '@/shared/lib/utils'
import { useVisualViewportHeight } from '@/shared/lib/useVisualViewportHeight'
import { Sheet, SheetContent, SheetDescription, SheetTitle } from '@/shared/ui/sheet'
import AppSidebar from './AppSidebar.vue'
import QuickJumpDialog from './QuickJumpDialog.vue'
import { openNavKey } from './nav'

/** `sidebarOnly`: on phones, the sidebar is the whole page (the room list). */
defineProps<{ sidebarOnly?: boolean; answering?: boolean }>()

/** The shell is as tall as what the phone shows, not as tall as the screen the keyboard covers. */
useVisualViewportHeight()

const chat = useChat()
const route = useRoute()

/** Rooms and agents are being fetched for the first time: the lists show their skeleton. */
const loadingDirectory = ref(false)
onMounted(async () => {
  if (chat.rooms.length) return
  loadingDirectory.value = true
  try {
    await chat.loadDirectory()
  } finally {
    loadingDirectory.value = false
  }
})

/** The phone's drawer: the same sidebar, a tap away from any page. Going somewhere closes it. */
const navOpen = ref(false)
provide(openNavKey, () => (navOpen.value = true))
watch(
  () => route?.fullPath, // no router in some unit tests
  () => (navOpen.value = false),
)
</script>

<template>
  <div class="flex h-[var(--app-height,100dvh)] overflow-hidden">
    <aside
      :class="cn(
        'flex-col border-r bg-sidebar text-sidebar-foreground',
        sidebarOnly ? 'page-in flex w-full lg:w-72' : 'hidden lg:flex lg:w-72',
      )"
    >
      <AppSidebar :answering="answering" :loading="loadingDirectory" :home="sidebarOnly" />
    </aside>

    <main v-if="!sidebarOnly || $slots.default" :class="cn('min-w-0 flex-1 flex-col', sidebarOnly ? 'hidden lg:flex' : 'flex')">
      <slot />
    </main>

    <Sheet v-model:open="navOpen">
      <SheetContent side="left" :show-close-button="false" class="w-[86%] max-w-[22rem] gap-0 rounded-r-3xl border-sidebar-border bg-sidebar p-0 text-base text-sidebar-foreground">
        <SheetTitle class="sr-only">Menu</SheetTitle>
        <SheetDescription class="sr-only">Rooms, settings, and your account.</SheetDescription>
        <AppSidebar :answering="answering" :loading="loadingDirectory" />
      </SheetContent>
    </Sheet>

    <QuickJumpDialog />
  </div>
</template>
