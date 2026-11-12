<script setup lang="ts">
import { ArrowLeft } from '@lucide/vue'
import { useRouter } from 'vue-router'
import AppShell from '@/app/AppShell.vue'
import NavButton from '@/app/NavButton.vue'
import { Button } from '@/shared/ui/button'

defineProps<{ title: string; description: string }>()
const router = useRouter()
</script>

<template>
  <AppShell>
    <div class="min-h-0 flex-1 overflow-y-auto">
      <div class="page-in mx-auto flex w-full max-w-3xl flex-col gap-7 px-4 pt-[max(1rem,env(safe-area-inset-top))] pb-10 sm:px-8 lg:pt-10">
        <header class="flex flex-col gap-3">
          <div class="-mx-2 flex items-center justify-between lg:hidden">
            <Button variant="ghost" size="icon" class="rounded-pill" aria-label="Back to rooms" @click="router.push('/')"><ArrowLeft /></Button>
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
