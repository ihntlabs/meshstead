<script setup lang="ts">
import { CircleAlert } from '@lucide/vue'
import { Alert, AlertDescription } from '@/shared/ui/alert'

/** `detail` (the provider's own error) only ever arrives for admins. */
defineProps<{ message: string; detail?: string }>()
</script>

<template>
  <Alert variant="destructive">
    <CircleAlert />
    <AlertDescription>
      <p>{{ message }}</p>
      <p v-if="detail" class="font-mono text-xs break-words opacity-80">{{ detail }}</p>
    </AlertDescription>
  </Alert>
</template>
