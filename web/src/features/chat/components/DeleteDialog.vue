<script setup lang="ts">
import { computed, ref } from 'vue'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import type { Loss } from '../types'

/**
 * The question before a chat or room is deleted for everyone in it: what goes, what can be downloaded first, and (for a
 * room that holds files) the room's name typed back. It is shown while it is mounted; the parent says what was chosen.
 * `loss` is null until the counts for the current workspace choice have been read (or when they could not be: `lossError`).
 * A room then asks for its name; a chat is held, because its one-line confirm is only honest with the consequences beside it.
 */
const props = defineProps<{
  kind: 'chat' | 'room'
  name: string
  loss: Loss | null
  /** The download link for the shared files, with the workspace's files too when `workspace` is true. */
  downloadUrl: (workspace: boolean) => string
  /** A chat in a private room may also clear that room's workspace. */
  canClearWorkspace?: boolean
  canArchive?: boolean
  busy?: boolean
  /** The counts could not be read: the dialog says so, and a chat stays held. */
  lossError?: boolean
  /** The server refused to count for this person (an admin who looks after a room without being in it): there are no counts to wait for. */
  countsWithheld?: boolean
}>()
const emit = defineEmits<{
  confirm: [clearWorkspace: boolean, forgetLearned: boolean]
  archive: []
  cancel: []
  'update:clearWorkspace': [value: boolean]
}>()

const clear = ref(false)
const typed = ref('')

const isRoom = computed(() => props.kind === 'room')
const known = computed(() => props.loss?.workspace === 'known')
const tooLarge = computed(() => props.loss?.workspace === 'tooLarge')
/** Typing the name stands between a room and its delete, unless the workspace is known to hold nothing. */
const nameRequired = computed(() => isRoom.value && !(props.loss?.workspace === 'known' && props.loss.workspaceFiles === 0))
/** A chat has no name to type, so what stands between it and its delete is having read what goes (unless the counts are withheld: there is nothing to read). */
const awaitingLoss = computed(() => !isRoom.value && props.loss === null && !props.countsWithheld)
const canDelete = computed(() => !props.busy && !awaitingLoss.value && (!nameRequired.value || typed.value === props.name))

/** A workspace too large to zip is left out of the download; a chat's workspace is in it only when its box is ticked. */
const withWorkspace = computed(() => !tooLarge.value && (isRoom.value || (props.canClearWorkspace === true && clear.value)))

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`
const wasWere = (n: number) => (n === 1 ? 'was' : 'were')

/** A file's size in the words a person uses (the C# FileSizes.Text): bytes, whole KB, or MB with one decimal. */
function fileSize(bytes: number): string {
  if (bytes < 1_024) return `${bytes} bytes`
  if (bytes < 1_048_576) return `${Math.floor(bytes / 1_024)} KB`
  return `${(bytes / 1_048_576).toFixed(1)} MB`
}

const workspaceSentence = computed(() => {
  const l = props.loss
  return l ? `${plural(l.workspaceFiles ?? 0, 'file', 'files')} (${fileSize(l.workspaceBytes ?? 0)})` : ''
})

/** The count line: null until the counts are read. */
const counts = computed<string | null>(() => {
  const l = props.loss
  if (!l) return null
  const shared = `${plural(l.sharedFiles, 'file', 'files')} ${wasWere(l.sharedFiles)} shared`
  if (!isRoom.value) return `${shared} in this chat.`
  if (known.value) return `This room's workspace has ${workspaceSentence.value}, and ${shared} in its ${plural(l.chats, 'chat', 'chats')}.`
  return `${shared} in this room's ${plural(l.chats, 'chat', 'chats')}.`
})

/**
 * The backup sentence names the server's number of days, so a chat waits for the counts rather than guess. A room's dialog
 * always says it is irreversible: while the counts are unread, or withheld from an admin who is not in the room, there is no
 * number to give, so it says "after the retention period". A chat whose counts are withheld says the same and is not held.
 */
const backup = computed(() => {
  if (props.loss) return `It is gone now, and out of backups within ${props.loss.backupDays} days.`
  return isRoom.value || props.countsWithheld ? 'It is gone now, and out of backups after the retention period.' : ''
})

/** Unticked: agents keep what they learned, for the people who could read it. */
const forget = ref(false)

function setClear(value: boolean) {
  clear.value = value
  emit('update:clearWorkspace', value)
}

function submit() {
  if (canDelete.value) emit('confirm', props.canClearWorkspace === true && clear.value, forget.value)
}
</script>

<template>
  <Dialog :open="true" @update:open="(open) => { if (!open) emit('cancel') }">
    <DialogContent class="sm:max-w-md" :show-close-button="false">
      <form class="grid gap-4" @submit.prevent="submit">
        <DialogHeader>
          <DialogTitle class="break-words">
            <template v-if="isRoom">Delete {{ name }} for everyone in it?</template>
            <template v-else>Delete this chat for everyone in it? {{ backup }}</template>
          </DialogTitle>
          <DialogDescription v-if="isRoom" class="break-words">{{ backup }}</DialogDescription>
          <DialogDescription v-else class="sr-only">What deleting this chat removes.</DialogDescription>
        </DialogHeader>

        <div class="flex flex-col gap-2 text-sm">
          <p v-if="!loss && !lossError && !countsWithheld" data-reading class="text-muted-foreground">Reading what this deletes…</p>
          <p v-if="lossError" data-loss-error role="alert" class="text-destructive">What this deletes couldn't be read. Close this and try again.</p>
          <p v-if="countsWithheld" data-withheld>You aren't in this room, so what it holds isn't shown to you.</p>
          <p v-if="loss?.offBoxCopy" data-off-box>Copies you keep elsewhere are yours to remove.</p>
          <p v-if="counts" data-counts class="break-words">{{ counts }}</p>
          <p v-if="loss && !isRoom && clear && known" data-workspace>The workspace has {{ workspaceSentence }}.</p>
          <p v-if="loss && tooLarge" data-too-large>The workspace is too large to download here. You can download the shared files alone.</p>
          <p v-if="loss?.workspace === 'unknown'" data-unknown>The workspace's size couldn't be read.</p>
          <p data-fixed class="text-muted-foreground">Files shared only with other people aren't counted or included.</p>
          <p data-memory class="text-muted-foreground">{{ isRoom ? "Notes agents pinned for this room are deleted with it, and aren't in the download. " : '' }}Agents keep what they learned from it, for the people who could read it.</p>
        </div>

        <label v-if="canClearWorkspace" class="flex min-h-11 cursor-pointer items-center gap-3 text-sm font-semibold">
          <Checkbox :model-value="clear" @update:model-value="(v) => setClear(v === true)" />
          Also clear the workspace
        </label>

        <label data-forget-learned class="flex min-h-11 cursor-pointer items-center gap-3 text-sm font-semibold">
          <Checkbox :model-value="forget" @update:model-value="(v) => (forget = v === true)" />
          Also forget what agents learned here
        </label>

        <Button v-if="loss" as-child variant="outline" class="justify-self-start">
          <a :href="downloadUrl(withWorkspace)" download>Download everything</a>
        </Button>

        <label v-if="nameRequired" class="flex flex-col gap-1.5 text-sm font-semibold">
          Type the room's name to confirm
          <Input v-model="typed" type="text" autocomplete="off" />
        </label>

        <DialogFooter>
          <Button v-if="canArchive" type="button" variant="outline" :disabled="busy" @click="emit('archive')">Archive instead</Button>
          <Button type="button" variant="outline" @click="emit('cancel')">Cancel</Button>
          <Button type="submit" variant="destructive" :disabled="!canDelete">Delete</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
