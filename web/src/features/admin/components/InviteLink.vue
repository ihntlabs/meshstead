<script setup lang="ts">
import { Check, Copy } from '@lucide/vue'
import { ref } from 'vue'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'

const props = defineProps<{ link: string; name: string }>()
const copied = ref(false)

async function copy() {
  await navigator.clipboard.writeText(props.link)
  copied.value = true
  setTimeout(() => (copied.value = false), 2000)
}
</script>

<template>
  <div class="invite flex flex-col gap-3 rounded-2xl bg-accent p-4 text-accent-foreground shadow-soft">
    <p class="text-[0.9375rem] font-semibold">Send this link to {{ name }}. It works once and expires in 3 days. It also lets them set a new password.</p>
    <div class="flex gap-2">
      <Input :model-value="link" readonly :aria-label="`Invite link for ${name}`" class="font-mono text-sm" @focus="($event.target as HTMLInputElement).select()" />
      <Button variant="outline" size="lg" class="shrink-0" @click="copy">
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
