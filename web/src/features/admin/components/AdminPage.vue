<script setup lang="ts">
import { ArrowLeft } from '@lucide/vue'
import { useRouter } from 'vue-router'
import AppShell from '@/app/AppShell.vue'
import { Button } from '@/shared/ui/button'

defineProps<{ title: string; description: string }>()
const router = useRouter()
</script>

<template>
  <AppShell>
    <div class="min-h-0 flex-1 overflow-y-auto">
      <div class="mx-auto flex w-full max-w-3xl flex-col gap-8 px-4 py-8 sm:px-8">
        <header class="flex items-start gap-2">
          <Button variant="ghost" size="icon" class="lg:hidden" aria-label="Back" @click="router.push('/')"><ArrowLeft /></Button>
          <div class="flex flex-col gap-1">
            <h1 class="font-serif text-[1.75rem] leading-tight font-semibold">{{ title }}</h1>
            <p class="text-muted-foreground">{{ description }}</p>
          </div>
        </header>
        <slot />
      </div>
    </div>
  </AppShell>
</template>
