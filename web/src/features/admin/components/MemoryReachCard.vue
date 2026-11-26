<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { getMemoryReach, setMemoryReach } from '../api'

const SAID = 'An agent uses what it learned only with people who could read where it was said.'
const EVERYONE = 'Anything people tell an agent can be used in any chat with anyone in this installation. Choose this only if no one here keeps things from each other.'

const queryClient = useQueryClient()
const reach = useQuery({ queryKey: keys.memoryReach(), queryFn: getMemoryReach })
const everyone = computed(() => reach.data.value?.everyone === true)
const confirming = ref(false)
/** Bumped on a cancel, so the radios redraw from the stored value rather than keep the click that was taken back. */
const drawn = ref(0)

const save = useMutation({
  mutationFn: (value: boolean) => setMemoryReach(value),
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.memoryReach() }),
  onError: () => toast.error("Memory reach couldn't be changed. Try again."),
})

/** Everyone here widens what every agent may say, so it is confirmed; going back to the walls is not. */
function choose(value: 'said' | 'everyone') {
  if (value === 'everyone' && !everyone.value) confirming.value = true
  else if (value === 'said' && everyone.value) save.mutate(false)
}

function cancel() {
  confirming.value = false
  drawn.value++
}

function confirmEveryone() {
  confirming.value = false
  save.mutate(true)
}
</script>

<template>
  <section data-memory-reach class="rounded-2xl border bg-card p-4 shadow-soft sm:p-5" aria-labelledby="memory-reach-title">
    <fieldset :key="drawn" :disabled="reach.isPending.value || save.isPending.value" class="flex flex-col gap-3">
      <legend id="memory-reach-title" class="font-serif text-base font-semibold text-card-foreground">Memory reach</legend>
      <label class="flex items-start gap-3">
        <input type="radio" name="memory-reach" value="said" class="mt-1" :checked="!everyone" @change="choose('said')" />
        <span class="flex flex-col"><span class="font-medium">Where it was said</span><span class="text-sm text-muted-foreground">{{ SAID }}</span></span>
      </label>
      <label class="flex items-start gap-3">
        <input type="radio" name="memory-reach" value="everyone" class="mt-1" :checked="everyone" @change="choose('everyone')" />
        <span class="flex flex-col"><span class="font-medium">Everyone here</span><span class="text-sm text-muted-foreground">{{ EVERYONE }}</span></span>
      </label>
    </fieldset>
    <Dialog :open="confirming" @update:open="(open: boolean) => { if (!open) cancel() }">
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Let every agent use what anyone told it?</DialogTitle>
          <DialogDescription>{{ EVERYONE }}</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button data-cancel-everyone variant="outline" @click="cancel">Cancel</Button>
          <Button data-confirm-everyone @click="confirmEveryone">Everyone here</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </section>
</template>
