<script setup lang="ts">
import { computed } from 'vue'
import type { Approval } from '../types'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'

const props = defineProps<{ approval: Approval; agentName: string; busy?: boolean }>()
defineEmits<{ grant: []; deny: [] }>()

const pretty = computed(() => {
  try {
    return JSON.stringify(JSON.parse(props.approval.arguments), null, 2)
  } catch {
    return props.approval.arguments
  }
})

const waiting = computed(() =>
  props.approval.target === 'person'
    ? `Only ${props.approval.ownerName} can approve this.`
    : `Waiting for ${props.approval.ownerName} or an admin to decide.`,
)
</script>

<template>
  <Alert>
    <AlertDescription>
      <p class="font-semibold">{{ agentName }} wants to use {{ approval.tool }}</p>
      <p>{{ approval.reason }}</p>
      <pre class="text-xs whitespace-pre-wrap break-words">{{ pretty }}</pre>
      <div v-if="approval.canApprove || approval.canDeny" class="flex gap-2">
        <Button v-if="approval.canApprove" type="button" :disabled="busy" @click="$emit('grant')">Approve</Button>
        <Button v-if="approval.canDeny" type="button" variant="outline" :disabled="busy" @click="$emit('deny')">Don't allow</Button>
      </div>
      <p v-if="!approval.canApprove" class="text-sm text-muted-foreground">{{ waiting }}</p>
    </AlertDescription>
  </Alert>
</template>
