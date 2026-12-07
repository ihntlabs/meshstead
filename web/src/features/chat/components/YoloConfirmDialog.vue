<script setup lang="ts">
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'

defineProps<{ open: boolean; busy?: boolean }>()
const emit = defineEmits<{ confirm: []; cancel: [] }>()
</script>

<template>
  <Dialog :open="open" @update:open="(v) => { if (!v) emit('cancel') }">
    <DialogContent class="sm:max-w-md" :show-close-button="false">
      <DialogHeader>
        <DialogTitle>Enable auto-approve for 8 hours?</DialogTitle>
        <DialogDescription>
          Your turns in this thread will automatically approve eligible workspace and tool actions without prompting.
          High-risk actions (job changes, workspace deletion, shared rooms, or other members' resources) still require approval.
        </DialogDescription>
      </DialogHeader>
      <DialogFooter>
        <Button type="button" variant="outline" :disabled="busy" @click="emit('cancel')">Cancel</Button>
        <Button type="button" :disabled="busy" @click="emit('confirm')">Enable auto-approve</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
