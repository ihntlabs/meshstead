<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { ref } from 'vue'
import { Eye, EyeOff } from '@lucide/vue'
import { cn } from '@/shared/lib/utils'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'

defineOptions({ inheritAttrs: false })

const props = withDefaults(defineProps<{
  showLabel?: string
  hideLabel?: string
  wrapperClass?: HTMLAttributes['class']
  class?: HTMLAttributes['class']
  disabled?: boolean
}>(), {
  showLabel: 'Show secret',
  hideLabel: 'Hide secret',
})

const modelValue = defineModel<string | number>({ default: '' })

const revealed = ref(false)
</script>

<template>
  <div :class="cn('relative', wrapperClass)">
    <Input
      v-model="modelValue"
      autocomplete="new-password"
      autocorrect="off"
      autocapitalize="none"
      spellcheck="false"
      v-bind="$attrs"
      :type="revealed ? 'text' : 'password'"
      :disabled="disabled"
      :class="cn('pr-10', props.class)"
    />
    <Button
      type="button"
      variant="ghost"
      size="icon-sm"
      :disabled="disabled"
      :aria-pressed="revealed"
      :aria-label="revealed ? hideLabel : showLabel"
      data-secret-toggle
      class="absolute top-1/2 right-1 -translate-y-1/2 text-muted-foreground hover:text-foreground pointer-coarse:min-h-11 pointer-coarse:min-w-11"
      @click="revealed = !revealed"
    >
      <EyeOff v-if="revealed" class="size-4" aria-hidden="true" />
      <Eye v-else class="size-4" aria-hidden="true" />
    </Button>
  </div>
</template>
