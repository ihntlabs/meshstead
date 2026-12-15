<script setup lang="ts">
import { ShieldAlert } from '@lucide/vue'
import { computed } from 'vue'
import {
  AlertDialog,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from '@/shared/ui/alert-dialog'
import { Button } from '@/shared/ui/button'
import { cn } from '@/shared/lib/utils'
import type { McpAppConfirmRequest } from './types'

const props = defineProps<{
  open: boolean
  request: McpAppConfirmRequest | null
}>()

const emit = defineEmits<{
  confirm: []
  cancel: []
}>()

const dialogOpen = computed({
  get: () => props.open,
  set: (value: boolean) => {
    if (!value) emit('cancel')
  },
})

const formattedArguments = computed(() => {
  if (!props.request) return '{}'
  try {
    return JSON.stringify(props.request.arguments, null, 2)
  } catch {
    return '{}'
  }
})

const effectBadgeClass = computed(() => {
  const effect = props.request?.toolEffect?.toLowerCase()
  if (effect === 'destructive' || effect === 'delete') {
    return 'border-destructive/35 bg-destructive/10 text-destructive'
  }
  if (effect === 'write' || effect === 'mutate') {
    return 'border-status-warning/35 bg-status-warning/10 text-status-warning'
  }
  return 'border-status-info/35 bg-status-info/10 text-status-info'
})

const confirmVariant = computed(() => {
  const effect = props.request?.toolEffect?.toLowerCase()
  return effect === 'destructive' || effect === 'delete' ? 'destructive' : 'default'
})
</script>

<template>
  <AlertDialog v-model:open="dialogOpen">
    <AlertDialogContent data-mcp-confirm-dialog class="sm:max-w-lg">
      <AlertDialogHeader>
        <AlertDialogTitle class="flex items-center gap-2">
          <ShieldAlert class="size-4 shrink-0 text-status-warning" />
          <span>Confirm MCP tool call</span>
        </AlertDialogTitle>
        <AlertDialogDescription>
          An interactive app from <strong class="text-foreground">{{ request?.serverName }}</strong> wants to run a tool.
        </AlertDialogDescription>
      </AlertDialogHeader>

      <div v-if="request" class="flex flex-col gap-2.5 text-sm">
        <div class="flex flex-wrap items-center gap-2">
          <code data-mcp-confirm-tool class="rounded-md border border-border bg-muted px-2 py-0.5 font-mono text-xs text-foreground">
            {{ request.toolName }}
          </code>
          <span
            v-if="request.toolEffect"
            data-mcp-confirm-effect
            :class="cn('inline-flex items-center rounded-pill border px-2 py-0.5 text-xs font-medium', effectBadgeClass)"
          >
            {{ request.toolEffect }}
          </span>
          <span
            v-if="request.untrusted"
            class="inline-flex items-center rounded-pill border border-status-warning/35 bg-status-warning/10 px-2 py-0.5 text-xs font-medium text-status-warning"
          >
            Untrusted server
          </span>
        </div>

        <p v-if="request.reason" class="text-xs text-muted-foreground break-words">
          {{ request.reason }}
        </p>

        <div class="flex flex-col gap-1">
          <span class="text-xs font-medium text-muted-foreground">Arguments</span>
          <pre
            data-mcp-confirm-args
            class="max-h-48 overflow-auto rounded-lg border border-border bg-code p-2.5 font-mono text-xs text-foreground"
          >{{ formattedArguments }}</pre>
        </div>
      </div>

      <AlertDialogFooter>
        <Button
          type="button"
          variant="outline"
          class="min-h-11 sm:min-h-9"
          data-mcp-confirm-cancel
          @click="emit('cancel')"
        >
          Decline
        </Button>
        <Button
          type="button"
          :variant="confirmVariant"
          class="min-h-11 sm:min-h-9"
          data-mcp-confirm-approve
          @click="emit('confirm')"
        >
          Allow tool call
        </Button>
      </AlertDialogFooter>
    </AlertDialogContent>
  </AlertDialog>
</template>
