<script setup lang="ts">
import { Check, Copy, KeyRound, Pencil, Plus, RefreshCw, ShieldOff, Trash2, Webhook } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, reactive, ref } from 'vue'
import { toast } from 'vue-sonner'
import { useWebhooks } from '@/features/admin/composables/useWebhooks'
import type { AdminWebhookView, WebhookProviderKind } from '@/features/admin/webhooksApi'
import { ApiError } from '@/shared/api/client'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'

const { query, webhooks, createMutation, updateMutation, rotateMutation, revokePreviousMutation, deleteMutation } = useWebhooks()
const { copy, isSupported } = useClipboard({ legacy: true })

const editorOpen = ref(false)
const editing = ref<AdminWebhookView | null>(null)
const deleting = ref<AdminWebhookView | null>(null)
const deleteDialogOpen = computed({
  get: () => Boolean(deleting.value),
  set: (value: boolean) => {
    if (!value && !deleteMutation.isPending.value) deleting.value = null
  },
})
const rotating = ref<AdminWebhookView | null>(null)
const rotateCustomSecret = ref('')
const revealedSecret = ref<{ name: string; endpointUrl: string; secret: string; overlapUntil?: string | null } | null>(null)
const copiedKey = ref<string | null>(null)
const formError = ref<string | null>(null)

const form = reactive<{
  name: string
  description: string
  provider: WebhookProviderKind
  enabled: boolean
  allowMemberBinding: boolean
  allowedEventsRaw: string
  maxSkewSeconds: number
  signingSecret: string
}>({
  name: '',
  description: '',
  provider: 'Generic',
  enabled: true,
  allowMemberBinding: true,
  allowedEventsRaw: '',
  maxSkewSeconds: 300,
  signingSecret: '',
})

const busy = computed(
  () =>
    createMutation.isPending.value
    || updateMutation.isPending.value
    || rotateMutation.isPending.value
    || revokePreviousMutation.isPending.value
    || deleteMutation.isPending.value,
)

function openCreate() {
  editing.value = null
  formError.value = null
  form.name = ''
  form.description = ''
  form.provider = 'Generic'
  form.enabled = true
  form.allowMemberBinding = true
  form.allowedEventsRaw = ''
  form.maxSkewSeconds = 300
  form.signingSecret = ''
  editorOpen.value = true
}

function openEdit(w: AdminWebhookView) {
  editing.value = w
  formError.value = null
  form.name = w.name
  form.description = w.description ?? ''
  form.provider = w.provider
  form.enabled = w.enabled
  form.allowMemberBinding = w.allowMemberBinding
  form.allowedEventsRaw = w.allowedEvents.join(', ')
  form.maxSkewSeconds = w.maxTimestampSkewSeconds
  form.signingSecret = ''
  editorOpen.value = true
}

function openRotate(w: AdminWebhookView) {
  rotateCustomSecret.value = ''
  rotating.value = w
}

function parseEvents(raw: string): string[] {
  return raw
    .split(',')
    .map((s) => s.trim().toLowerCase())
    .filter(Boolean)
}

async function submitEditor() {
  formError.value = null
  const name = form.name.trim()
  if (!name) {
    formError.value = 'Webhook name is required.'
    return
  }
  const allowedEvents = parseEvents(form.allowedEventsRaw)
  try {
    if (editing.value) {
      await updateMutation.mutateAsync({
        id: editing.value.id,
        input: {
          name,
          description: form.description.trim() || null,
          enabled: form.enabled,
          allowMemberBinding: form.allowMemberBinding,
          allowedEvents,
          maxTimestampSkewSeconds: form.maxSkewSeconds,
        },
      })
      toast.success(`Updated webhook ${name}.`)
      editorOpen.value = false
    } else {
      const res = await createMutation.mutateAsync({
        name,
        description: form.description.trim() || null,
        provider: form.provider,
        allowedEvents,
        maxTimestampSkewSeconds: form.maxSkewSeconds,
        allowMemberBinding: form.allowMemberBinding,
        signingSecret: form.signingSecret.trim() || null,
      })
      editorOpen.value = false
      revealedSecret.value = {
        name: res.webhook.name,
        endpointUrl: res.webhook.endpointUrl,
        secret: res.signingSecret,
      }
      toast.success(`Created webhook ${res.webhook.name}.`)
    }
  } catch (err) {
    formError.value = err instanceof ApiError ? err.message : 'Could not save webhook.'
  }
}

async function confirmRotateSecret() {
  const target = rotating.value
  if (!target) return
  try {
    const res = await rotateMutation.mutateAsync({
      id: target.id,
      input: { signingSecret: rotateCustomSecret.value.trim() || null },
    })
    rotating.value = null
    rotateCustomSecret.value = ''
    revealedSecret.value = {
      name: res.webhook.name,
      endpointUrl: res.webhook.endpointUrl,
      secret: res.signingSecret,
      overlapUntil: res.previousSecretExpiresAt,
    }
    toast.success(`Rotated signing secret for ${target.name}.`)
  } catch (err) {
    toast.error(err instanceof ApiError ? err.message : 'Could not rotate secret.')
  }
}

async function revokePrevious(w: AdminWebhookView) {
  try {
    await revokePreviousMutation.mutateAsync(w.id)
    toast.success(`Revoked previous signing secret for ${w.name}.`)
  } catch (err) {
    toast.error(err instanceof ApiError ? err.message : 'Could not revoke previous secret.')
  }
}

async function confirmDelete() {
  if (!deleting.value || deleteMutation.isPending.value) return
  const target = deleting.value
  try {
    await deleteMutation.mutateAsync(target.id)
    deleting.value = null
    toast.success(`Deleted webhook ${target.name}.`)
  } catch (err) {
    toast.error(err instanceof ApiError ? err.message : 'Could not delete webhook.')
  }
}

async function copyText(key: string, value: string, label: string) {
  if (!isSupported.value) {
    toast.error(`Clipboard unavailable in this browser context; copy ${label.toLowerCase()} manually.`)
    return
  }
  try {
    await copy(value)
    copiedKey.value = key
    toast.success(`${label} copied.`)
    setTimeout(() => {
      if (copiedKey.value === key) copiedKey.value = null
    }, 2000)
  } catch {
    toast.error(`Could not copy ${label.toLowerCase()}; select and copy manually.`)
  }
}
</script>

<template>
  <div class="space-y-4">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 class="text-base font-semibold text-foreground">Inbound webhooks</h2>
        <p class="text-sm text-muted-foreground">
          Create org-scoped endpoints (<code class="font-mono text-xs">/api/webhooks/…</code>) to wake Arrival Jobs from GitHub, Linear, or custom HMAC senders.
        </p>
      </div>
      <Button data-webhook-create size="sm" :disabled="busy" @click="openCreate">
        <Plus class="size-4" />
        <span>New webhook</span>
      </Button>
    </div>

    <div
      v-if="revealedSecret"
      data-webhook-secret-banner
      class="rounded-lg border border-border bg-muted/50 p-4 space-y-2"
    >
      <div class="flex items-start justify-between gap-3">
        <div>
          <p class="text-sm font-semibold text-foreground flex items-center gap-1.5">
            <KeyRound class="size-4 text-primary" />
            <span>Signing secret for {{ revealedSecret.name }}</span>
          </p>
          <p class="text-xs text-muted-foreground">
            Copy this signing secret now — it is sealed with AES-256-GCM and will never be shown again.
            <span v-if="revealedSecret.overlapUntil">
              Previous secret remains valid until {{ new Date(revealedSecret.overlapUntil).toLocaleString() }}.
            </span>
          </p>
        </div>
        <Button size="sm" variant="ghost" @click="revealedSecret = null">Dismiss</Button>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <code data-revealed-secret class="rounded bg-background px-2.5 py-1.5 font-mono text-xs text-foreground border border-border break-all">
          {{ revealedSecret.secret }}
        </code>
        <Button size="sm" variant="outline" @click="copyText('revealed-secret', revealedSecret.secret, 'Signing secret')">
          <Check v-if="copiedKey === 'revealed-secret'" class="size-3.5" />
          <Copy v-else class="size-3.5" />
          <span>Copy secret</span>
        </Button>
      </div>
    </div>

    <div v-if="query.isPending.value" class="space-y-3">
      <Skeleton class="h-28 w-full rounded-lg" />
      <Skeleton class="h-28 w-full rounded-lg" />
    </div>

    <div
      v-else-if="query.isError.value"
      data-webhooks-error
      role="alert"
      class="rounded-lg border border-destructive/40 bg-destructive/10 p-4 text-sm text-destructive flex items-center justify-between gap-3"
    >
      <span>Could not load inbound webhooks.</span>
      <Button size="sm" variant="outline" @click="query.refetch()">Retry</Button>
    </div>

    <div
      v-else-if="webhooks.length === 0"
      data-webhooks-empty
      class="rounded-lg border border-dashed border-border p-8 text-center space-y-2"
    >
      <Webhook class="mx-auto size-8 text-muted-foreground" />
      <p class="text-sm font-medium text-foreground">No inbound webhooks yet</p>
      <p class="text-xs text-muted-foreground">
        Create a webhook endpoint here, then bind an Arrival Job on the Jobs page to trigger on incoming events.
      </p>
    </div>

    <div v-else class="space-y-3">
      <Card v-for="w in webhooks" :key="w.id" :data-webhook-id="w.id">
        <CardHeader class="pb-3">
          <div class="flex flex-wrap items-start justify-between gap-2">
            <div class="space-y-1 min-w-0">
              <div class="flex flex-wrap items-center gap-2">
                <CardTitle class="text-base">{{ w.name }}</CardTitle>
                <Badge variant="secondary">{{ w.provider }}</Badge>
                <Badge :variant="w.enabled ? 'default' : 'outline'">
                  {{ w.enabled ? 'Enabled' : 'Disabled' }}
                </Badge>
                <Badge v-if="!w.allowMemberBinding" variant="outline">Admin only</Badge>
                <Badge v-if="w.hasPreviousSecretOverlap" variant="outline">Rotation overlap active</Badge>
              </div>
              <CardDescription v-if="w.description">{{ w.description }}</CardDescription>
            </div>
            <div class="flex flex-wrap items-center gap-1.5">
              <Button
                size="sm"
                variant="outline"
                :disabled="busy"
                :aria-label="`Edit ${w.name}`"
                @click="openEdit(w)"
              >
                <Pencil class="size-3.5" />
                <span>Edit</span>
              </Button>
              <Button
                size="sm"
                variant="outline"
                :disabled="busy"
                :aria-label="`Rotate secret ${w.name}`"
                @click="openRotate(w)"
              >
                <RefreshCw class="size-3.5" />
                <span>Rotate secret</span>
              </Button>
              <Button
                v-if="w.hasPreviousSecretOverlap"
                size="sm"
                variant="outline"
                :disabled="busy"
                :aria-label="`Revoke previous secret ${w.name}`"
                @click="revokePrevious(w)"
              >
                <ShieldOff class="size-3.5" />
                <span>Revoke previous</span>
              </Button>
              <Button
                size="sm"
                variant="destructive"
                :disabled="busy"
                :aria-label="`Delete ${w.name}`"
                @click="deleting = w"
              >
                <Trash2 class="size-3.5" />
                <span>Delete</span>
              </Button>
            </div>
          </div>
        </CardHeader>
        <CardContent class="space-y-2 text-xs text-muted-foreground">
          <div class="flex flex-wrap items-center gap-2">
            <span class="font-medium text-foreground">Endpoint URL:</span>
            <code class="rounded bg-muted px-2 py-0.5 font-mono text-foreground break-all">{{ w.endpointUrl }}</code>
            <Button
              size="sm"
              variant="ghost"
              class="h-7 px-2"
              @click="copyText(`url-${w.id}`, w.endpointUrl, 'Endpoint URL')"
            >
              <Check v-if="copiedKey === `url-${w.id}`" class="size-3.5" />
              <Copy v-else class="size-3.5" />
            </Button>
          </div>
          <div class="flex flex-wrap items-center gap-4">
            <span>Received: <strong class="text-foreground">{{ w.receivedCount }}</strong></span>
            <span>Duplicates: <strong class="text-foreground">{{ w.duplicateCount }}</strong></span>
            <span>Skipped (busy): <strong class="text-foreground">{{ w.skippedBusyCount }}</strong></span>
            <span v-if="w.lastReceivedAt">
              Last event: <strong class="text-foreground">{{ w.lastEventType ?? 'webhook' }}</strong> ({{ new Date(w.lastReceivedAt).toLocaleString() }})
            </span>
          </div>
          <div v-if="w.allowedEvents.length > 0" class="flex flex-wrap items-center gap-1.5">
            <span>Allowed events:</span>
            <Badge v-for="ev in w.allowedEvents" :key="ev" variant="outline" class="font-mono text-[11px]">
              {{ ev }}
            </Badge>
          </div>
        </CardContent>
      </Card>
    </div>

    <Dialog v-model:open="editorOpen">
      <DialogContent class="max-h-[90dvh] max-w-md overflow-y-auto">
        <DialogHeader>
          <DialogTitle>{{ editing ? 'Edit webhook' : 'Create inbound webhook' }}</DialogTitle>
          <DialogDescription>
            {{ editing ? 'Update name, status, and event filters. Endpoint URL and provider remain fixed.' : 'Generate an unguessable endpoint URL and HMAC signing secret (or paste a provider-issued secret).' }}
          </DialogDescription>
        </DialogHeader>
        <form class="space-y-4" @submit.prevent="submitEditor">
          <div class="space-y-1.5">
            <Label for="wh-name">Name</Label>
            <Input id="wh-name" v-model="form.name" placeholder="GitHub CI & Releases" />
          </div>
          <div class="space-y-1.5">
            <Label for="wh-desc">Description</Label>
            <Input id="wh-desc" v-model="form.description" placeholder="Optional note for team members" />
          </div>
          <div class="space-y-1.5">
            <Label for="wh-provider">Provider</Label>
            <Select v-model="form.provider" :disabled="Boolean(editing)">
              <SelectTrigger id="wh-provider" class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="Generic">Generic (Meshstead HMAC / Standard Webhooks)</SelectItem>
                <SelectItem value="GitHub">GitHub (X-Hub-Signature-256)</SelectItem>
                <SelectItem value="Linear">Linear (Linear-Signature)</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div v-if="!editing" class="space-y-1.5">
            <Label for="wh-secret">Signing secret (optional — leave blank to auto-generate)</Label>
            <SecretInput
              id="wh-secret"
              v-model="form.signingSecret"
              autocomplete="off"
              placeholder="Paste Linear / Svix secret if provider issues its own"
            />
          </div>
          <div class="space-y-1.5">
            <Label for="wh-events">Allowed events (comma-separated, blank for all)</Label>
            <Input
              id="wh-events"
              v-model="form.allowedEventsRaw"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              placeholder="push, pull_request, release"
            />
          </div>
          <div class="space-y-1.5">
            <Label for="wh-skew">Max timestamp skew (seconds, 30–900)</Label>
            <Input id="wh-skew" v-model.number="form.maxSkewSeconds" type="number" min="30" max="900" />
          </div>
          <label class="flex cursor-pointer items-center gap-2 text-sm text-foreground">
            <Checkbox
              :model-value="form.allowMemberBinding"
              @update:model-value="(v) => { form.allowMemberBinding = v === true }"
            />
            <span>Allow org members to bind Arrival Jobs to this webhook</span>
          </label>
          <label v-if="editing" class="flex cursor-pointer items-center gap-2 text-sm text-foreground">
            <Checkbox
              :model-value="form.enabled"
              @update:model-value="(v) => { form.enabled = v === true }"
            />
            <span>Webhook enabled</span>
          </label>
          <p v-if="formError" class="text-sm text-destructive">{{ formError }}</p>
          <DialogFooter>
            <Button type="button" variant="outline" @click="editorOpen = false">Cancel</Button>
            <Button type="submit" :disabled="busy">{{ editing ? 'Save' : 'Create webhook' }}</Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>

    <Dialog :open="Boolean(rotating)" @update:open="(v) => { if (!v) rotating = null }">
      <DialogContent class="max-w-md">
        <DialogHeader>
          <DialogTitle>Rotate signing secret for {{ rotating?.name }}?</DialogTitle>
          <DialogDescription>
            <span v-if="rotating?.hasPreviousSecretOverlap" class="text-destructive font-medium">
              A 24-hour rotation overlap is already active — rotating again will immediately invalidate the older secret.
            </span>
            <span v-else>
              The current secret stays valid for 24 hours so you can update the sender without downtime.
            </span>
          </DialogDescription>
        </DialogHeader>
        <div class="space-y-1.5 py-2">
          <Label for="wh-rotate-secret">New signing secret (optional — leave blank to auto-generate)</Label>
          <SecretInput
            id="wh-rotate-secret"
            v-model="rotateCustomSecret"
            autocomplete="off"
            placeholder="Paste Linear / Svix secret or leave blank"
          />
        </div>
        <DialogFooter>
          <Button type="button" variant="outline" @click="rotating = null">Cancel</Button>
          <Button type="button" :disabled="busy" @click="confirmRotateSecret">Rotate secret</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <ConfirmDialog
      v-model:open="deleteDialogOpen"
      title="Delete inbound webhook?"
      :description="deleting ? `Delete ${deleting.name}? Any Arrival Jobs bound to it will stop receiving deliveries.` : ''"
      confirm-label="Delete"
      confirming-label="Deleting…"
      confirm-test-id="confirm-delete-webhook"
      variant="destructive"
      :busy="deleteMutation.isPending.value"
      @confirm="confirmDelete"
    />
  </div>
</template>
