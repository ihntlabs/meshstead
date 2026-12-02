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
        <DialogTitle>Turn on yolo mode for 8 hours?</DialogTitle>
        <DialogDescription>
          Your own named turns in this chat will auto-approve eligible risky actions on your own workspace and tools without asking.
          Job changes, whole-workspace deletes, fork bombs, and anything belonging to a shared room or another person still ask.
        </DialogDescription>
      </DialogHeader>
      <DialogFooter>
        <Button type="button" variant="outline" :disabled="busy" @click="emit('cancel')">Cancel</Button>
        <Button type="button" :disabled="busy" @click="emit('confirm')">Turn on yolo</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
