<script setup lang="ts">
import { CircleAlert, RotateCcw } from '@lucide/vue'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'

/** `detail` (the provider's own error) only ever arrives for admins. */
withDefaults(
  defineProps<{
    message: string
    detail?: string
    canRetry?: boolean
    retrying?: boolean
  }>(),
  {
    canRetry: false,
    retrying: false,
  },
)

const emit = defineEmits<{ retry: [] }>()
</script>

<template>
  <Alert variant="destructive" class="rounded-2xl border-destructive/30 bg-destructive/[0.06] px-4 py-3 has-[>svg]:gap-x-3 dark:bg-destructive/10">
    <CircleAlert />
    <AlertDescription class="flex items-start justify-between gap-3 text-[0.9375rem] text-foreground!">
      <div class="min-w-0 flex-1">
        <p>{{ message }}</p>
        <p v-if="detail" class="mt-1 font-mono text-xs break-words text-muted-foreground">{{ detail }}</p>
      </div>
      <Button
        v-if="canRetry"
        type="button"
        variant="outline"
        size="sm"
        data-retry-turn
        class="h-7 shrink-0 pointer-coarse:h-8 px-2.5 text-xs"
        :disabled="retrying"
        @click="emit('retry')"
      >
        <Spinner v-if="retrying" class="size-3" />
        <RotateCcw v-else class="size-3" />
        {{ retrying ? 'Retrying…' : 'Retry' }}
      </Button>
    </AlertDescription>
  </Alert>
</template>
