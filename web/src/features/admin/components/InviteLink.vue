<script setup lang="ts">
import { Check, Copy } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'

const props = defineProps<{ link: string; name: string }>()
const { copy, copied } = useClipboard({ copiedDuring: 2000, legacy: true })
</script>

<template>
  <div class="invite flex flex-col gap-3 rounded-2xl bg-accent p-4 text-accent-foreground shadow-soft">
    <p class="text-[0.9375rem] font-semibold">Invite link for {{ name }} (single-use, expires in 3 days).</p>
    <div class="flex gap-2">
      <Input :model-value="link" readonly :aria-label="`Invite link for ${name}`" class="font-mono text-sm" @focus="($event.target as HTMLInputElement).select()" />
      <Button variant="outline" size="lg" class="shrink-0" @click="copy(props.link)">
        <Check v-if="copied" data-icon="inline-start" />
        <Copy v-else data-icon="inline-start" />
        {{ copied ? 'Copied' : 'Copy' }}
      </Button>
    </div>
  </div>
</template>

<style scoped>
.invite { animation: rise-in var(--motion-slow) var(--ease-settle) both; }
</style>
