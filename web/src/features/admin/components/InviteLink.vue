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
  <div class="flex flex-col gap-2 rounded-xl bg-accent p-4 text-accent-foreground">
    <p class="text-sm">Send this link to {{ name }}. It works once and expires in 3 days.</p>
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
