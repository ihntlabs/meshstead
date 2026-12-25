<script lang="ts">
import type { InjectionKey } from 'vue'

const EMBEDDED_PAGE_KEY: InjectionKey<boolean> = Symbol('embedded-admin-page')
</script>

<script setup lang="ts">
import { ArrowLeft } from '@lucide/vue'
import { computed, inject, provide } from 'vue'
import { useRouter } from 'vue-router'
import AppShell from '@/app/AppShell.vue'
import NavButton from '@/app/NavButton.vue'
import { Button } from '@/shared/ui/button'

const props = withDefaults(defineProps<{ title: string; description: string; back?: 'settings' | 'chats'; wide?: boolean }>(), { back: 'settings', wide: false })
const router = useRouter()
const embedded = inject(EMBEDDED_PAGE_KEY, false)
if (!embedded) provide(EMBEDDED_PAGE_KEY, true)

// On a settings or admin page the sidebar already shows the settings menu, so the phone's back
// button lands on /settings; the settings index itself goes straight back to the chats.
const backTo = computed(() => (props.back === 'chats' ? '/' : '/settings'))
</script>

<template>
  <div v-if="embedded" class="flex flex-col gap-6">
    <slot />
  </div>
  <AppShell v-else>
    <div class="min-h-0 flex-1 scroll-pb-24 overflow-y-auto">
      <div
        class="page-in mx-auto flex w-full flex-col gap-7 px-4 pt-[max(1rem,env(safe-area-inset-top))] pb-10 sm:px-8 lg:pt-10"
        :class="wide ? 'max-w-5xl' : 'max-w-3xl'"
      >
        <header class="flex flex-col gap-3">
          <div class="flex items-center justify-between lg:hidden">
            <Button variant="ghost" size="icon" class="rounded-pill pointer-coarse:min-h-11 pointer-coarse:min-w-11" :aria-label="back === 'chats' ? 'Back to rooms' : 'Back to settings'" @click="router.push(backTo)"><ArrowLeft /></Button>
            <NavButton />
          </div>
          <div class="flex flex-col gap-1.5">
            <h1 class="font-serif text-[2rem] leading-[1.15] font-semibold tracking-[-0.015em]">{{ title }}</h1>
            <p class="max-w-prose text-[1.0625rem] leading-relaxed text-muted-foreground">{{ description }}</p>
          </div>
        </header>
        <slot />
      </div>
    </div>
  </AppShell>
</template>
