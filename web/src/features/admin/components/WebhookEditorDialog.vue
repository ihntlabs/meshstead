<script setup lang="ts">
import { computed, reactive, shallowRef, useId, watch } from 'vue'
import type { AdminWebhookView, WebhookProviderKind } from '@/features/admin/webhooksApi'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'

export interface WebhookEditorSubmit {
  name: string
  description: string | null
  provider: WebhookProviderKind
  enabled: boolean
  allowMemberBinding: boolean
  allowedEvents: string[]
  maxTimestampSkewSeconds: number
  signingSecret: string | null
}

const props = defineProps<{
  editing: AdminWebhookView | null
  busy: boolean
  formError: string | null
}>()

const emit = defineEmits<{
  submit: [payload: WebhookEditorSubmit]
}>()

const open = defineModel<boolean>('open', { required: true })

const PROVIDER_META: Record<
  WebhookProviderKind,
  {
    signatureHeader: string
    signatureHint: string
    secretPlaceholder: string
    eventsPlaceholder: string
    suggestedEvents: string[]
  }
> = {
  GitHub: {
    signatureHeader: 'X-Hub-Signature-256',
    signatureHint: 'Verifies HMAC-SHA256 payloads using the X-Hub-Signature-256 header.',
    secretPlaceholder: 'GitHub webhook secret',
    eventsPlaceholder: 'push, pull_request, issues, release',
    suggestedEvents: ['push', 'pull_request', 'issues', 'release'],
  },
  Linear: {
    signatureHeader: 'Linear-Signature',
    signatureHint: 'Verifies HMAC-SHA256 payloads using the Linear-Signature header.',
    secretPlaceholder: 'Linear signing secret',
    eventsPlaceholder: 'Issue, Comment, Project',
    suggestedEvents: ['Issue', 'Comment', 'Project'],
  },
  Generic: {
    signatureHeader: 'X-Meshstead-Signature',
    signatureHint: 'Verifies HMAC-SHA256 payloads using X-Meshstead-Signature (or Standard Webhooks headers).',
    secretPlaceholder: 'Custom HMAC secret (leave blank to auto-generate)',
    eventsPlaceholder: 'deploy.succeeded, alert.fired',
    suggestedEvents: [],
  },
}

const idPrefix = useId()
const localError = shallowRef<string | null>(null)
const advancedOpen = shallowRef(false)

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

watch(
  [open, () => props.editing],
  ([isOpen, target]) => {
    if (!isOpen) return
    localError.value = null
    if (target) {
      form.name = target.name
      form.description = target.description ?? ''
      form.provider = target.provider
      form.enabled = target.enabled
      form.allowMemberBinding = target.allowMemberBinding
      form.allowedEventsRaw = target.allowedEvents.join(', ')
      form.maxSkewSeconds = target.maxTimestampSkewSeconds
      form.signingSecret = ''
      advancedOpen.value = target.allowedEvents.length > 0 || target.maxTimestampSkewSeconds !== 300
    } else {
      form.name = ''
      form.description = ''
      form.provider = 'Generic'
      form.enabled = true
      form.allowMemberBinding = true
      form.allowedEventsRaw = ''
      form.maxSkewSeconds = 300
      form.signingSecret = ''
      advancedOpen.value = false
    }
  },
  { immediate: true },
)

const providerMeta = computed(() => PROVIDER_META[form.provider])

function parseEventTokens(raw: string): string[] {
  return raw
    .split(',')
    .map((s) => s.trim())
    .filter(Boolean)
}

const activeEventsLower = computed(() => new Set(parseEventTokens(form.allowedEventsRaw).map((e) => e.toLowerCase())))

function toggleSuggestedEvent(eventName: string) {
  const existing = parseEventTokens(form.allowedEventsRaw)
  const lower = eventName.toLowerCase()
  const next = existing.some((e) => e.toLowerCase() === lower)
    ? existing.filter((e) => e.toLowerCase() !== lower)
    : [...existing, eventName]
  form.allowedEventsRaw = next.join(', ')
}

function onAdvancedToggle(e: Event) {
  advancedOpen.value = (e.target as HTMLDetailsElement).open
}

const advancedSummary = computed(() => {
  const count = parseEventTokens(form.allowedEventsRaw).length
  const parts: string[] = []
  if (count > 0) parts.push(`${count} event filter${count === 1 ? '' : 's'}`)
  if (form.maxSkewSeconds !== 300) parts.push(`${form.maxSkewSeconds}s skew`)
  return parts.join(' · ') || 'Event filters & timestamp skew'
})

const displayError = computed(() => localError.value ?? props.formError)

function handleSubmit() {
  localError.value = null
  const name = form.name.trim()
  if (!name) {
    localError.value = 'Webhook name is required.'
    return
  }
  const allowedEvents = parseEventTokens(form.allowedEventsRaw).map((s) => s.toLowerCase())
  emit('submit', {
    name,
    description: form.description.trim() || null,
    provider: form.provider,
    enabled: form.enabled,
    allowMemberBinding: form.allowMemberBinding,
    allowedEvents,
    maxTimestampSkewSeconds: form.maxSkewSeconds,
    signingSecret: form.signingSecret.trim() || null,
  })
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-lg" data-webhook-editor-dialog>
      <DialogHeader>
        <DialogTitle>{{ editing ? 'Edit webhook' : 'Create inbound webhook' }}</DialogTitle>
        <DialogDescription>
          {{ editing ? 'Update name, status, and security filters. Endpoint URL and provider remain fixed.' : 'Generate an unguessable endpoint URL and HMAC signing secret (or paste a provider-issued secret).' }}
        </DialogDescription>
      </DialogHeader>

      <form class="min-w-0 space-y-4" autocomplete="off" @submit.prevent="handleSubmit">
        <div class="space-y-1.5">
          <Label :for="`${idPrefix}-name`">Name</Label>
          <Input
            :id="`${idPrefix}-name`"
            v-model="form.name"
            data-webhook-name
            autocomplete="off"
            data-1p-ignore="true"
            data-lpignore="true"
            :placeholder="form.provider === 'Linear' ? 'Linear Issue Updates' : 'GitHub CI & Releases'"
          />
        </div>

        <div class="space-y-1.5">
          <Label :for="`${idPrefix}-desc`">Description</Label>
          <Input
            :id="`${idPrefix}-desc`"
            v-model="form.description"
            data-webhook-desc
            autocomplete="off"
            data-1p-ignore="true"
            data-lpignore="true"
            placeholder="Optional note for team members"
          />
        </div>

        <div class="min-w-0 space-y-1.5">
          <Label :for="`${idPrefix}-provider`">Provider</Label>
          <Select v-model="form.provider" :disabled="Boolean(editing)">
            <SelectTrigger :id="`${idPrefix}-provider`" data-webhook-provider class="w-full min-w-0 overflow-hidden *:data-[slot=select-value]:block *:data-[slot=select-value]:min-w-0 *:data-[slot=select-value]:truncate">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="Generic">Generic (X-Meshstead-Signature / Standard Webhooks)</SelectItem>
              <SelectItem value="GitHub">GitHub (X-Hub-Signature-256)</SelectItem>
              <SelectItem value="Linear">Linear (Linear-Signature)</SelectItem>
            </SelectContent>
          </Select>
          <p data-webhook-signature-hint class="text-xs text-muted-foreground">
            Signature header: <code class="font-mono text-foreground">{{ providerMeta.signatureHeader }}</code>. {{ providerMeta.signatureHint }}
          </p>
        </div>

        <div v-if="!editing" class="space-y-1.5">
          <Label :for="`${idPrefix}-secret`">Signing secret (optional — leave blank to auto-generate)</Label>
          <SecretInput
            :id="`${idPrefix}-secret`"
            v-model="form.signingSecret"
            data-webhook-secret
            autocomplete="new-password"
            data-1p-ignore="true"
            data-lpignore="true"
            :placeholder="providerMeta.secretPlaceholder"
          />
        </div>

        <details
          data-webhook-advanced
          :open="advancedOpen"
          class="rounded-xl border border-border/70 bg-muted/20 px-3.5 py-2.5"
          @toggle="onAdvancedToggle"
        >
          <summary class="flex min-w-0 cursor-pointer list-none items-center justify-between gap-2 text-xs font-medium text-foreground pointer-coarse:min-h-11">
            <span class="shrink-0">Advanced security</span>
            <span class="min-w-0 truncate text-right text-[11px] font-normal text-muted-foreground">{{ advancedSummary }}</span>
          </summary>

          <div class="mt-3 space-y-3 border-t border-border/60 pt-3">
            <div class="space-y-1.5">
              <Label :for="`${idPrefix}-events`">Allowed events (comma-separated, blank for all)</Label>
              <Input
                :id="`${idPrefix}-events`"
                v-model="form.allowedEventsRaw"
                data-webhook-events
                autocorrect="off"
                autocapitalize="off"
                spellcheck="false"
                :placeholder="providerMeta.eventsPlaceholder"
              />
              <div v-if="providerMeta.suggestedEvents.length" class="flex flex-wrap gap-1.5 pt-1">
                <Button
                  v-for="ev in providerMeta.suggestedEvents"
                  :key="ev"
                  type="button"
                  size="sm"
                  class="h-7 px-2 font-mono text-xs pointer-coarse:min-h-11"
                  :variant="activeEventsLower.has(ev.toLowerCase()) ? 'secondary' : 'outline'"
                  :aria-pressed="activeEventsLower.has(ev.toLowerCase())"
                  :data-webhook-event-chip="ev"
                  @click="toggleSuggestedEvent(ev)"
                >
                  {{ ev }}
                </Button>
              </div>
            </div>

            <div class="space-y-1.5">
              <Label :for="`${idPrefix}-skew`">Max timestamp skew (seconds, 30–900)</Label>
              <Input
                :id="`${idPrefix}-skew`"
                v-model.number="form.maxSkewSeconds"
                data-webhook-skew
                type="number"
                min="30"
                max="900"
              />
            </div>
          </div>
        </details>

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

        <p v-if="displayError" role="alert" class="text-sm text-destructive">{{ displayError }}</p>

        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="open = false">Cancel</Button>
          <Button type="submit" class="pointer-coarse:min-h-11" :disabled="busy">{{ editing ? 'Save' : 'Create webhook' }}</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
