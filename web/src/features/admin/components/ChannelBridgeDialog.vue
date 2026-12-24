<script setup lang="ts">
import { computed, reactive, shallowRef, useId, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { ChannelBridgeAdminView, ChannelBridgePreset, CreateChannelBridgeInput } from '../api'
import { BRIDGE_PRESET_BY_ID, BRIDGE_SLUG_RE, CHANNEL_BRIDGE_PRESETS, slugifyBridgeName } from './channelBridgePresets'

const props = defineProps<{
  editing: ChannelBridgeAdminView | null
  initialPreset?: ChannelBridgePreset
  busy: boolean
  formError: string | null
}>()

const emit = defineEmits<{
  submit: [payload: CreateChannelBridgeInput]
}>()

const open = defineModel<boolean>('open', { required: true })

const idPrefix = useId()
const localError = shallowRef<string | null>(null)
const advancedOpen = shallowRef(false)
const slugTouched = shallowRef(false)

const form = reactive({
  preset: 'matrix' as ChannelBridgePreset,
  displayName: '',
  slug: '',
  outboundUrl: '',
  signingSecret: '',
  enabled: true,
  allowPrivateNetwork: false,
  supportsEdits: true,
  supportsButtons: false,
  supportsThreads: true,
  supportsTyping: true,
  supportsFiles: true,
})

function applyPresetDefaults(preset: ChannelBridgePreset, resetIdentity: boolean) {
  const meta = BRIDGE_PRESET_BY_ID[preset]
  form.preset = preset
  form.supportsEdits = meta.supportsEdits
  form.supportsButtons = meta.supportsButtons
  form.supportsThreads = meta.supportsThreads
  form.supportsTyping = meta.supportsTyping
  form.supportsFiles = meta.supportsFiles
  if (resetIdentity) {
    form.displayName = meta.defaultDisplayName
    form.slug = meta.defaultSlug
    slugTouched.value = false
  }
}

watch(
  [open, () => props.editing, () => props.initialPreset],
  ([isOpen, target, presetHint]) => {
    if (!isOpen) return
    localError.value = null
    if (target) {
      form.preset = target.preset
      form.displayName = target.displayName
      form.slug = target.slug
      form.outboundUrl = target.outboundUrl
      form.signingSecret = ''
      form.enabled = target.enabled
      form.allowPrivateNetwork = target.allowPrivateNetwork
      form.supportsEdits = target.supportsEdits
      form.supportsButtons = target.supportsButtons
      form.supportsThreads = target.supportsThreads
      form.supportsTyping = target.supportsTyping
      form.supportsFiles = target.supportsFiles
      slugTouched.value = true
      advancedOpen.value = target.allowPrivateNetwork
    } else {
      form.outboundUrl = ''
      form.signingSecret = ''
      form.enabled = true
      form.allowPrivateNetwork = false
      advancedOpen.value = false
      applyPresetDefaults(presetHint ?? 'matrix', true)
    }
  },
  { immediate: true },
)

const presetMeta = computed(() => BRIDGE_PRESET_BY_ID[form.preset])
const displayError = computed(() => localError.value ?? props.formError)

const capabilityFields: { key: 'supportsEdits' | 'supportsButtons' | 'supportsThreads' | 'supportsTyping' | 'supportsFiles'; label: string }[] = [
  { key: 'supportsEdits', label: 'Supports edits' },
  { key: 'supportsButtons', label: 'Supports buttons' },
  { key: 'supportsThreads', label: 'Supports threads' },
  { key: 'supportsTyping', label: 'Supports typing' },
  { key: 'supportsFiles', label: 'Supports files' },
]

const advancedSummary = computed(() => {
  const count = capabilityFields.filter((c) => form[c.key]).length
  const parts = [`${count}/5 capabilities`]
  if (form.allowPrivateNetwork) parts.push('Private/LAN allowed')
  return parts.join(' · ')
})

function onPresetChange(value: unknown) {
  if (typeof value !== 'string') return
  const next = value as ChannelBridgePreset
  if (!BRIDGE_PRESET_BY_ID[next]) return
  if (props.editing) {
    form.preset = next
    return
  }
  const prevDefaultName = BRIDGE_PRESET_BY_ID[form.preset].defaultDisplayName
  const keepName = form.displayName.trim().length > 0 && form.displayName !== prevDefaultName
  applyPresetDefaults(next, !keepName)
  if (keepName && !slugTouched.value) {
    form.slug = slugifyBridgeName(form.displayName) || BRIDGE_PRESET_BY_ID[next].defaultSlug
  }
}

function onDisplayNameInput(value: string | number) {
  const text = String(value)
  form.displayName = text
  if (!props.editing && !slugTouched.value) {
    form.slug = slugifyBridgeName(text)
  }
}

function onSlugInput(value: string | number) {
  slugTouched.value = true
  form.slug = String(value).toLowerCase().trim()
}

function onAdvancedToggle(e: Event) {
  advancedOpen.value = (e.target as HTMLDetailsElement).open
}

function handleSubmit() {
  localError.value = null
  const displayName = form.displayName.trim()
  const slug = form.slug.trim().toLowerCase()
  const outboundUrl = form.outboundUrl.trim()

  if (!displayName) {
    localError.value = 'Display name is required.'
    return
  }
  if (!BRIDGE_SLUG_RE.test(slug)) {
    localError.value = 'Slug must be 2–32 lowercase letters, numbers, or hyphens and start with a letter or number.'
    return
  }
  try {
    const parsed = new URL(outboundUrl)
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
      localError.value = 'Outbound URL must start with http:// or https://.'
      return
    }
  } catch {
    localError.value = 'Enter a valid Outbound URL (for example, https://bridge.example.com/meshstead/outbound).'
    return
  }

  emit('submit', {
    preset: form.preset,
    displayName,
    slug,
    outboundUrl,
    signingSecret: form.signingSecret.trim() || null,
    enabled: form.enabled,
    allowPrivateNetwork: form.allowPrivateNetwork,
    supportsEdits: form.supportsEdits,
    supportsButtons: form.supportsButtons,
    supportsThreads: form.supportsThreads,
    supportsTyping: form.supportsTyping,
    supportsFiles: form.supportsFiles,
  })
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-lg" data-bridge-dialog>
      <DialogHeader>
        <DialogTitle>{{ editing ? `Edit ${editing.displayName}` : 'Add channel bridge' }}</DialogTitle>
        <DialogDescription>
          {{ editing ? 'Update outbound routing, status, and bridge-v1 capability flags.' : 'Connect an external messaging bridge using the signed bridge-v1 HTTP protocol.' }}
        </DialogDescription>
      </DialogHeader>

      <form class="min-w-0 space-y-4" autocomplete="off" @submit.prevent="handleSubmit">
        <div class="min-w-0 space-y-1.5">
          <Label :for="`${idPrefix}-preset`">Preset</Label>
          <Select :model-value="form.preset" :disabled="busy" @update:model-value="onPresetChange">
            <SelectTrigger :id="`${idPrefix}-preset`" data-bridge-preset class="w-full min-w-0">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="p in CHANNEL_BRIDGE_PRESETS" :key="p.id" :value="p.id">
                {{ p.label }}
              </SelectItem>
            </SelectContent>
          </Select>
          <p class="text-xs text-muted-foreground">{{ presetMeta.description }}</p>
        </div>

        <div class="space-y-1.5">
          <Label :for="`${idPrefix}-name`">Display name</Label>
          <Input
            :id="`${idPrefix}-name`"
            :model-value="form.displayName"
            data-bridge-display-name
            autocomplete="off"
            placeholder="Matrix"
            :disabled="busy"
            @update:model-value="onDisplayNameInput"
          />
        </div>

        <div class="space-y-1.5">
          <Label :for="`${idPrefix}-slug`">Slug</Label>
          <Input
            :id="`${idPrefix}-slug`"
            :model-value="form.slug"
            data-bridge-slug
            class="font-mono"
            autocorrect="off"
            autocapitalize="off"
            spellcheck="false"
            placeholder="matrix"
            :disabled="busy || Boolean(editing)"
            @update:model-value="onSlugInput"
          />
          <p class="text-xs text-muted-foreground">
            Channel ID: <code class="font-mono text-foreground">bridge:{{ form.slug || 'slug' }}</code>
          </p>
        </div>

        <div class="space-y-1.5">
          <Label :for="`${idPrefix}-url`">Outbound URL</Label>
          <Input
            :id="`${idPrefix}-url`"
            v-model="form.outboundUrl"
            data-bridge-outbound-url
            type="url"
            autocorrect="off"
            autocapitalize="off"
            spellcheck="false"
            :placeholder="presetMeta.outboundUrlPlaceholder"
            :disabled="busy"
          />
        </div>

        <div class="space-y-1.5">
          <Label :for="`${idPrefix}-secret`">
            {{ editing ? 'Signing secret (leave blank to keep current)' : 'Signing secret (optional — leave blank to auto-generate)' }}
          </Label>
          <SecretInput
            :id="`${idPrefix}-secret`"
            v-model="form.signingSecret"
            data-bridge-signing-secret
            :disabled="busy"
            :placeholder="editing?.signingSecretSet ? `Saved (••••${editing.signingSecretLast4 ?? ''}) — enter to replace` : 'Auto-generated 32-byte secret'"
          />
        </div>

        <label class="flex cursor-pointer items-center gap-2 text-sm text-foreground pointer-coarse:min-h-11">
          <Checkbox
            data-bridge-enabled
            :model-value="form.enabled"
            :disabled="busy"
            @update:model-value="(v) => { form.enabled = v === true }"
          />
          <span>Enabled</span>
        </label>

        <details
          data-bridge-advanced
          :open="advancedOpen"
          class="rounded-xl border border-border/70 bg-muted/20 px-3.5 py-2.5"
          @toggle="onAdvancedToggle"
        >
          <summary class="flex min-w-0 cursor-pointer list-none items-center justify-between gap-2 text-xs font-medium text-foreground pointer-coarse:min-h-11">
            <span class="shrink-0">Advanced options</span>
            <span class="min-w-0 truncate text-right text-[11px] font-normal text-muted-foreground">{{ advancedSummary }}</span>
          </summary>

          <div class="mt-3 space-y-3 border-t border-border/60 pt-3">
            <div class="space-y-2">
              <p class="text-xs font-medium text-foreground">Capabilities</p>
              <div class="grid grid-cols-1 gap-2 sm:grid-cols-2">
                <label
                  v-for="cap in capabilityFields"
                  :key="cap.key"
                  class="flex cursor-pointer items-center gap-2 text-sm text-foreground pointer-coarse:min-h-11"
                >
                  <Checkbox
                    :data-bridge-cap="cap.key"
                    :model-value="form[cap.key]"
                    :disabled="busy"
                    @update:model-value="(v) => { form[cap.key] = v === true }"
                  />
                  <span>{{ cap.label }}</span>
                </label>
              </div>
            </div>

            <div class="border-t border-border/60 pt-3">
              <label class="flex cursor-pointer items-start gap-2 text-sm text-foreground pointer-coarse:min-h-11">
                <Checkbox
                  data-bridge-allow-private
                  :model-value="form.allowPrivateNetwork"
                  :disabled="busy"
                  class="mt-0.5"
                  @update:model-value="(v) => { form.allowPrivateNetwork = v === true }"
                />
                <span>
                  Allow private/LAN outbound URL
                  <span class="block text-xs text-muted-foreground">
                    Permits RFC 1918, loopback, and container-network targets. Keep off for public internet bridges.
                  </span>
                </span>
              </label>
            </div>
          </div>
        </details>

        <p v-if="displayError" data-bridge-form-error role="alert" class="text-sm text-destructive">
          {{ displayError }}
        </p>

        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="busy" @click="open = false">
            Cancel
          </Button>
          <Button type="submit" data-bridge-submit class="pointer-coarse:min-h-11" :disabled="busy">
            {{ busy ? 'Saving…' : editing ? 'Save changes' : 'Create bridge' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
