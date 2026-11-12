<script setup lang="ts">
import { CircleAlert } from '@lucide/vue'
import { Alert, AlertDescription } from '@/shared/ui/alert'

/** `detail` (the provider's own error) only ever arrives for admins. */
defineProps<{ message: string; detail?: string }>()
</script>

<template>
  <Alert variant="destructive" class="rounded-2xl border-destructive/30 bg-destructive/[0.06] px-4 py-3 has-[>svg]:gap-x-3 dark:bg-destructive/10">
    <CircleAlert />
    <AlertDescription class="text-[0.9375rem] text-foreground!">
      <p>{{ message }}</p>
      <p v-if="detail" class="mt-1 font-mono text-xs break-words text-muted-foreground">{{ detail }}</p>
    </AlertDescription>
  </Alert>
</template>
