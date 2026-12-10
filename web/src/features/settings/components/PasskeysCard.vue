<script setup lang="ts">
import { KeyRound, Pencil, Plus, Trash2 } from '@lucide/vue'
import { computed, shallowRef } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Spinner } from '@/shared/ui/spinner'
import type { PasskeySummary } from '../signInApi'

const props = defineProps<{
  passkeys: PasskeySummary[]
  canRemoveLast: boolean
  ssoOnly: boolean
  recentSignIn: boolean
  busy: boolean
  error: string
  addPasskeyAction: (name?: string) => Promise<boolean>
  renamePasskeyAction: (id: string, name: string) => Promise<boolean>
  deletePasskeyAction: (id: string) => Promise<boolean>
}>()

const emit = defineEmits<{
  requireReverify: []
}>()

const showAddForm = shallowRef(false)
const newPasskeyName = shallowRef('')

const editingId = shallowRef<string | null>(null)
const editingName = shallowRef('')

const confirmDeleteTarget = shallowRef<PasskeySummary | null>(null)
const deleteDialogOpen = computed({
  get: () => confirmDeleteTarget.value !== null,
  set: (v: boolean) => {
    if (!v) confirmDeleteTarget.value = null
  },
})

const isLastLocked = computed(() => !props.canRemoveLast && props.passkeys.length <= 1)

function formatDate(iso: string): string {
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return iso
  return d.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })
}

function formatTransport(t: string): string {
  switch (t) {
    case 'internal':
      return 'This device'
    case 'hybrid':
      return 'Cross-device'
    case 'usb':
      return 'USB'
    case 'nfc':
      return 'NFC'
    case 'ble':
      return 'Bluetooth'
    default:
      return t
  }
}

function openAdd() {
  if (!props.recentSignIn) {
    emit('requireReverify')
    return
  }
  newPasskeyName.value = ''
  showAddForm.value = true
}

async function submitAdd() {
  if (!props.recentSignIn) {
    emit('requireReverify')
    return
  }
  const ok = await props.addPasskeyAction(newPasskeyName.value.trim() || undefined)
  if (ok) {
    newPasskeyName.value = ''
    showAddForm.value = false
  }
}

function startRename(pk: PasskeySummary) {
  editingId.value = pk.id
  editingName.value = pk.name ?? ''
}

function cancelRename() {
  editingId.value = null
  editingName.value = ''
}

async function submitRename(id: string) {
  const trimmed = editingName.value.trim()
  if (!trimmed) return
  const ok = await props.renamePasskeyAction(id, trimmed)
  if (ok) {
    editingId.value = null
    editingName.value = ''
  }
}

function promptDelete(pk: PasskeySummary) {
  if (!props.recentSignIn) {
    emit('requireReverify')
    return
  }
  confirmDeleteTarget.value = pk
}

async function confirmDelete() {
  if (!confirmDeleteTarget.value) return
  const targetId = confirmDeleteTarget.value.id
  const ok = await props.deletePasskeyAction(targetId)
  if (ok) {
    confirmDeleteTarget.value = null
  } else {
    confirmDeleteTarget.value = null
  }
}
</script>

<template>
  <Card data-card="passkeys">
    <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-3">
      <div class="flex flex-col gap-1">
        <CardTitle>Passkeys</CardTitle>
        <CardDescription>Use fingerprint, face, or security keys to sign in without typing a password.</CardDescription>
      </div>
      <Button
        v-if="!ssoOnly && !showAddForm"
        type="button"
        variant="outline"
        size="sm"
        class="min-h-11 sm:min-h-9"
        data-passkey-add-open
        :disabled="busy"
        @click="openAdd"
      >
        <Plus data-icon="inline-start" />
        Add passkey
      </Button>
    </CardHeader>
    <CardContent class="flex flex-col gap-4">
      <form
        v-if="showAddForm && !ssoOnly"
        data-form="passkey-add"
        class="flex flex-col gap-3 rounded-xl border border-border bg-secondary/30 p-3.5"
        @submit.prevent="submitAdd"
      >
        <Field>
          <FieldLabel for="new-passkey-name">Passkey label (optional)</FieldLabel>
          <Input
            id="new-passkey-name"
            v-model="newPasskeyName"
            maxlength="64"
            placeholder="e.g. MacBook Touch ID, YubiKey"
          />
        </Field>
        <div class="flex flex-wrap gap-2">
          <Button type="submit" size="sm" class="min-h-11 sm:min-h-9" data-passkey-add-submit :disabled="busy">
            <Spinner v-if="busy" data-icon="inline-start" />
            Create passkey
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="sm"
            class="min-h-11 sm:min-h-9"
            :disabled="busy"
            @click="showAddForm = false"
          >
            Cancel
          </Button>
        </div>
      </form>

      <p v-if="error" data-passkey-error role="alert" class="text-sm font-semibold text-destructive">{{ error }}</p>

      <p v-if="passkeys.length === 0" class="text-sm text-muted-foreground" data-passkeys-empty>
        No passkeys registered yet.
      </p>

      <ul v-else class="flex flex-col gap-2.5" data-passkeys-list>
        <li
          v-for="pk in passkeys"
          :key="pk.id"
          :data-passkey-id="pk.id"
          class="flex flex-col gap-2.5 rounded-xl border border-border bg-card p-3.5 sm:flex-row sm:items-center sm:justify-between"
        >
          <div class="flex min-w-0 flex-1 flex-col gap-1">
            <form
              v-if="editingId === pk.id"
              data-form="passkey-rename"
              class="flex flex-wrap items-center gap-2"
              @submit.prevent="submitRename(pk.id)"
            >
              <Input
                v-model="editingName"
                aria-label="Passkey label"
                maxlength="64"
                required
                class="h-9 max-w-xs"
                data-passkey-rename-input
              />
              <Button type="submit" size="sm" :disabled="busy || !editingName.trim()" data-passkey-rename-save>Save</Button>
              <Button type="button" size="sm" variant="ghost" :disabled="busy" @click="cancelRename">Cancel</Button>
            </form>
            <template v-else>
              <div class="flex flex-wrap items-center gap-2">
                <KeyRound class="size-4 shrink-0 text-muted-foreground" />
                <span class="font-medium text-foreground">{{ pk.name || 'Passkey' }}</span>
                <Badge v-if="pk.isBackedUp" variant="secondary">Synced</Badge>
                <Badge v-else variant="outline">Device-bound</Badge>
                <Badge v-for="t in pk.transports" :key="t" variant="outline">{{ formatTransport(t) }}</Badge>
              </div>
              <p class="text-xs text-muted-foreground">Added {{ formatDate(pk.createdAt) }}</p>
            </template>
          </div>

          <div v-if="editingId !== pk.id" class="flex shrink-0 items-center gap-2">
            <Button
              type="button"
              variant="outline"
              size="sm"
              class="min-h-11 sm:min-h-9"
              data-passkey-rename
              :disabled="busy"
              @click="startRename(pk)"
            >
              <Pencil data-icon="inline-start" />
              Rename
            </Button>
            <Button
              type="button"
              variant="outline"
              size="sm"
              class="min-h-11 text-destructive sm:min-h-9"
              data-passkey-delete
              :disabled="busy || isLastLocked"
              @click="promptDelete(pk)"
            >
              <Trash2 data-icon="inline-start" />
              Remove
            </Button>
          </div>
        </li>
      </ul>

      <p v-if="isLastLocked && passkeys.length > 0" class="text-xs text-muted-foreground" data-passkey-last-guard>
        Add another sign-in method before removing your last passkey.
      </p>
    </CardContent>
  </Card>

  <ConfirmDialog
    v-model:open="deleteDialogOpen"
    title="Remove passkey"
    :description="`Remove ${confirmDeleteTarget?.name || 'this passkey'}? You will be signed out everywhere else.`"
    confirm-label="Remove passkey"
    confirming-label="Removing…"
    confirm-test-id="confirm-delete-passkey"
    :busy="busy"
    @confirm="confirmDelete"
  />
</template>
