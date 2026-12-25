<script setup lang="ts">
import { Activity, Check, Copy, KeyRound, Pencil, RefreshCw, ShieldAlert, Trash2, Webhook } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, nextTick, ref, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import type { ChannelBridgeAdminView, ChannelBridgeTestResult } from '../api'
import { BRIDGE_PRESET_BY_ID, bridgeInboundUrl } from './channelBridgePresets'

const props = defineProps<{
  bridge: ChannelBridgeAdminView
  revealedSecret: string | null
  testResult: ChannelBridgeTestResult | null
  busy: boolean
  testing: boolean
  rotating: boolean
  removing: boolean
}>()

const emit = defineEmits<{
  edit: []
  test: []
  rotateSecret: []
  remove: []
  dismissSecret: []
}>()

const inboundInputId = useId()
const { copy, copied, text: copiedText } = useClipboard({ copiedDuring: 2000, legacy: true })

const confirmRemoveOpen = ref(false)
const confirmRotateOpen = ref(false)
const awaitingRemove = ref(false)
const awaitingRotate = ref(false)

watch(
  () => props.removing,
  (now, prev) => {
    if (prev && !now && awaitingRemove.value) {
      awaitingRemove.value = false
      confirmRemoveOpen.value = false
    }
  },
)

watch(
  () => props.rotating,
  (now, prev) => {
    if (prev && !now && awaitingRotate.value) {
      awaitingRotate.value = false
      confirmRotateOpen.value = false
    }
  },
)

const presetMeta = computed(() => BRIDGE_PRESET_BY_ID[props.bridge.preset] ?? BRIDGE_PRESET_BY_ID.custom)
const inboundUrl = computed(() =>
  bridgeInboundUrl(props.bridge.slug, props.bridge.inboundWebhookUrl, props.bridge.inboundWebhookPath),
)

const capabilities = computed(() => [
  { key: 'edits', label: 'Edits', enabled: props.bridge.supportsEdits },
  { key: 'buttons', label: 'Buttons', enabled: props.bridge.supportsButtons },
  { key: 'threads', label: 'Threads', enabled: props.bridge.supportsThreads },
  { key: 'typing', label: 'Typing', enabled: props.bridge.supportsTyping },
  { key: 'files', label: 'Files', enabled: props.bridge.supportsFiles },
])

const removeDescription = computed(() => {
  const count = props.bridge.linkedCount
  const scope = count > 0 ? `${count} linked ${count === 1 ? 'person' : 'people'}` : 'all linked accounts'
  return `Removing ${props.bridge.displayName} (bridge:${props.bridge.slug}) deletes its signing secret and disconnects ${scope}.`
})

const webhookCopied = computed(() => copied.value && copiedText.value === inboundUrl.value)
const secretCopied = computed(() => Boolean(props.revealedSecret) && copied.value && copiedText.value === props.revealedSecret)

async function copyValue(value: string, label: string) {
  try {
    await copy(value)
    toast.success(`${label} copied.`)
  } catch {
    toast.error(`Could not copy ${label.toLowerCase()}. Copy it manually instead.`)
  }
}

async function handleConfirmRotate() {
  if (props.rotating) return
  awaitingRotate.value = true
  emit('rotateSecret')
  await nextTick()
  if (awaitingRotate.value && !props.rotating) {
    awaitingRotate.value = false
    confirmRotateOpen.value = false
  }
}

async function handleConfirmRemove() {
  if (props.removing) return
  awaitingRemove.value = true
  emit('remove')
  await nextTick()
  if (awaitingRemove.value && !props.removing) {
    awaitingRemove.value = false
    confirmRemoveOpen.value = false
  }
}
</script>

<template>
  <div class="flex flex-col gap-4" :data-bridge-panel="bridge.slug">
    <div
      v-if="revealedSecret"
      data-bridge-secret-banner
      class="space-y-2.5 rounded-xl border border-primary/30 bg-primary/5 p-4"
    >
      <div class="flex flex-wrap items-start justify-between gap-2">
        <div class="min-w-0">
          <p class="flex items-center gap-1.5 text-sm font-semibold text-foreground">
            <KeyRound class="size-4 shrink-0 text-primary" />
            <span>Signing secret for {{ bridge.displayName }}</span>
          </p>
          <p class="mt-0.5 text-xs text-muted-foreground">
            Copy this secret now. It is stored encrypted and will not be shown again. Configure your bridge to sign inbound webhooks with <code class="font-mono text-foreground">X-Meshstead-Signature</code>.
          </p>
        </div>
        <Button type="button" variant="ghost" size="sm" class="pointer-coarse:min-h-11" data-bridge-secret-dismiss @click="emit('dismissSecret')">
          Dismiss
        </Button>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <code
          data-bridge-revealed-secret
          class="min-w-0 break-all rounded-md border border-border bg-background px-2.5 py-1.5 font-mono text-xs text-foreground"
        >
          {{ revealedSecret }}
        </code>
        <Button
          type="button"
          variant="outline"
          size="sm"
          class="pointer-coarse:min-h-11"
          data-bridge-copy-secret
          @click="copyValue(revealedSecret, 'Signing secret')"
        >
          <Check v-if="secretCopied" class="size-3.5" aria-hidden="true" />
          <Copy v-else class="size-3.5" aria-hidden="true" />
          <span>{{ secretCopied ? 'Copied' : 'Copy secret' }}</span>
        </Button>
      </div>
    </div>

    <Card>
      <CardHeader>
        <div class="flex flex-wrap items-start justify-between gap-3">
          <div class="min-w-0 space-y-1">
            <CardTitle class="flex flex-wrap items-center gap-2">
              <Webhook class="size-4 shrink-0" />
              <span>{{ bridge.displayName }}</span>
              <Badge variant="outline" class="font-normal">{{ presetMeta.label }}</Badge>
              <Badge data-bridge-status :variant="bridge.enabled ? 'default' : 'secondary'">
                {{ bridge.enabled ? 'Enabled' : 'Paused' }}
              </Badge>
            </CardTitle>
            <CardDescription>
              Custom HTTP bridge (<code class="font-mono text-xs">bridge:{{ bridge.slug }}</code>) using <code class="font-mono text-xs">bridge-v1</code> HMAC-SHA256 signing.
            </CardDescription>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <Button type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" data-bridge-edit :disabled="busy" @click="emit('edit')">
              <Pencil class="size-3.5" />
              <span>Edit</span>
            </Button>
            <Button type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" data-bridge-test :disabled="busy" @click="emit('test')">
              <Activity class="size-3.5" />
              <span>{{ testing ? 'Testing…' : 'Test bridge' }}</span>
            </Button>
            <Button type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" data-bridge-rotate :disabled="busy" @click="confirmRotateOpen = true">
              <RefreshCw class="size-3.5" />
              <span>{{ rotating ? 'Rotating…' : 'Rotate secret' }}</span>
            </Button>
            <Button
              type="button"
              variant="outline"
              size="sm"
              class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
              data-bridge-remove
              :disabled="busy"
              @click="confirmRemoveOpen = true"
            >
              <Trash2 class="size-3.5" />
              <span>Remove</span>
            </Button>
          </div>
        </div>
      </CardHeader>

      <CardContent class="flex flex-col gap-5">
        <div
          v-if="testResult"
          data-bridge-test-result
          role="status"
          class="rounded-xl border px-3.5 py-2.5 text-sm"
          :class="testResult.ok
            ? 'border-status-success/40 bg-status-success/10 text-status-success'
            : 'border-destructive/40 bg-destructive/10 text-destructive'"
        >
          <p class="font-medium">
            {{ testResult.ok ? 'Bridge ping succeeded' : 'Bridge ping failed' }}
            <span class="font-mono text-xs font-normal opacity-90">
              · {{ testResult.latencyMs }}ms<template v-if="testResult.statusCode !== null"> · HTTP {{ testResult.statusCode }}</template>
            </span>
          </p>
          <p v-if="!testResult.ok && testResult.error" class="mt-0.5 text-xs">
            {{ testResult.error }}
          </p>
        </div>

        <div class="space-y-1.5">
          <Label :for="inboundInputId">Inbound webhook URL</Label>
          <div class="flex flex-col gap-2 sm:flex-row sm:items-center">
            <Input
              :id="inboundInputId"
              :model-value="inboundUrl"
              data-bridge-inbound-url
              readonly
              autocorrect="off"
              autocapitalize="off"
              spellcheck="false"
              class="font-mono text-xs"
            />
            <Button
              type="button"
              variant="outline"
              class="shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
              data-bridge-copy-inbound
              @click="copyValue(inboundUrl, 'Inbound webhook URL')"
            >
              <Check v-if="webhookCopied" class="size-3.5" aria-hidden="true" />
              <Copy v-else class="size-3.5" aria-hidden="true" />
              <span>{{ webhookCopied ? 'Copied' : 'Copy URL' }}</span>
            </Button>
          </div>
          <p class="text-xs text-muted-foreground">
            Send signed <code class="font-mono">POST</code> requests with <code class="font-mono">X-Meshstead-Signature: t=&lt;unix&gt;,v1=&lt;hmac-sha256&gt;</code>.
          </p>
        </div>

        <dl class="grid grid-cols-1 gap-3 border-t border-border/60 pt-4 text-sm sm:grid-cols-2">
          <div class="min-w-0 space-y-0.5">
            <dt class="text-xs text-muted-foreground">Outbound URL</dt>
            <dd class="flex flex-wrap items-center gap-2 break-all font-mono text-xs text-foreground">
              <span>{{ bridge.outboundUrl }}</span>
              <Badge v-if="bridge.allowPrivateNetwork" variant="outline" class="gap-1 border-status-warning/40 bg-status-warning/10 font-sans text-[11px] font-medium text-status-warning">
                <ShieldAlert class="size-3" />
                <span>Private/LAN allowed</span>
              </Badge>
            </dd>
          </div>

          <div class="space-y-0.5">
            <dt class="text-xs text-muted-foreground">Signing secret</dt>
            <dd class="font-mono text-xs text-foreground">
              {{ bridge.signingSecretSet ? `Configured · ••••${bridge.signingSecretLast4 ?? ''}` : 'Not set' }}
            </dd>
          </div>

          <div class="space-y-0.5">
            <dt class="text-xs text-muted-foreground">Linked people</dt>
            <dd data-bridge-linked-count class="text-foreground">{{ bridge.linkedCount }}</dd>
          </div>

          <div class="space-y-1">
            <dt class="text-xs text-muted-foreground">Capabilities</dt>
            <dd class="flex flex-wrap gap-1.5">
              <Badge
                v-for="cap in capabilities"
                :key="cap.key"
                :variant="cap.enabled ? 'secondary' : 'outline'"
                class="text-[11px]"
                :class="cap.enabled ? '' : 'text-muted-foreground opacity-70'"
              >
                {{ cap.label }}{{ cap.enabled ? '' : ' (off)' }}
              </Badge>
            </dd>
          </div>
        </dl>
      </CardContent>
    </Card>

    <ConfirmDialog
      v-model:open="confirmRotateOpen"
      :title="`Rotate signing secret for ${bridge.displayName}?`"
      description="The previous secret stops working immediately once rotated. Update your bridge service with the new secret right away."
      confirm-label="Rotate secret"
      confirming-label="Rotating…"
      variant="default"
      :busy="rotating"
      confirm-test-id="confirm-rotate-bridge-secret"
      @confirm="handleConfirmRotate"
    />

    <ConfirmDialog
      v-model:open="confirmRemoveOpen"
      :title="`Remove ${bridge.displayName} bridge?`"
      :description="removeDescription"
      confirm-label="Remove bridge"
      confirming-label="Removing…"
      variant="destructive"
      :busy="removing"
      confirm-test-id="confirm-remove-bridge"
      @confirm="handleConfirmRemove"
    />
  </div>
</template>
