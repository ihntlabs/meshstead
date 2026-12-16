<script setup lang="ts">
import { AlertTriangle, Calendar, Check, Lock, Mail, ShieldCheck, X } from '@lucide/vue'
import { computed, onBeforeUnmount, ref, useId, useTemplateRef, watch } from 'vue'
import { Alert } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import type { MailCalAccessMode, MailCalConfigRequest, MailCalConfigSubmitPayload } from '../types'

const props = defineProps<{
  configRequest: MailCalConfigRequest
  agentName: string
  targetName?: string
  busy?: boolean
  error?: string | null
}>()

const emit = defineEmits<{
  submit: [payload: MailCalConfigSubmitPayload]
  cancel: []
}>()

const uid = useId()
const labelId = `${uid}-label`
const addressId = `${uid}-address`
const passwordId = `${uid}-password`
const imapEndpointId = `${uid}-imap-endpoint`
const imapTlsId = `${uid}-imap-tls`
const smtpEndpointId = `${uid}-smtp-endpoint`
const smtpTlsId = `${uid}-smtp-tls`
const calDavUrlId = `${uid}-caldav-url`
const connectCalDavId = `${uid}-connect-caldav`

const accessModeOptions: { value: MailCalAccessMode; label: string }[] = [
  { value: 'read_only', label: 'Read Only' },
  { value: 'draft_only', label: 'Draft Only' },
  { value: 'full', label: 'Full' },
]

const label = ref(props.configRequest.defaultLabel || 'personal')
const accountAddress = ref(props.configRequest.suggestedAddress ?? '')
const password = ref('')
const imapEndpoint = ref(props.configRequest.imapEndpoint ?? '')
const imapUseTls = ref(props.configRequest.imapUseTls)
const smtpEndpoint = ref(props.configRequest.smtpEndpoint ?? '')
const smtpUseTls = ref(props.configRequest.smtpUseTls)
const calDavUrl = ref(props.configRequest.calDavUrl ?? '')
const connectCalDav = ref(props.configRequest.offerCalDav && props.configRequest.target === 'fastmail')
const mailAccessMode = ref<MailCalAccessMode>(props.configRequest.defaultAccessMode || 'full')
const accessModeGroup = useTemplateRef<HTMLElement>('accessModeGroup')
const localError = ref<string | null>(null)

function onAccessModeKeydown(event: KeyboardEvent, index: number) {
  if (props.busy) return
  let nextIndex: number | null = null
  if (event.key === 'ArrowRight' || event.key === 'ArrowDown') nextIndex = (index + 1) % accessModeOptions.length
  else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') nextIndex = (index - 1 + accessModeOptions.length) % accessModeOptions.length
  else if (event.key === 'Home') nextIndex = 0
  else if (event.key === 'End') nextIndex = accessModeOptions.length - 1
  if (nextIndex === null) return
  event.preventDefault()
  const nextOpt = accessModeOptions[nextIndex]
  if (!nextOpt) return
  mailAccessMode.value = nextOpt.value
  const radios = accessModeGroup.value?.querySelectorAll<HTMLElement>('[role="radio"]')
  radios?.[nextIndex]?.focus()
}

function clearSecrets() {
  password.value = ''
  localError.value = null
}

watch(
  () => props.configRequest.status,
  (status) => {
    if (status !== 'pending') clearSecrets()
  },
)

onBeforeUnmount(() => {
  clearSecrets()
})

const isCustomEndpoint = computed(() => !props.configRequest.isPinnedPreset)
const isMailTarget = computed(() => props.configRequest.target === 'fastmail' || props.configRequest.target === 'imap_smtp')
const isCustomImap = computed(() => isCustomEndpoint.value && props.configRequest.target === 'imap_smtp')
const isCustomCalDav = computed(() => isCustomEndpoint.value && props.configRequest.target === 'caldav')
const isFastmail = computed(() => props.configRequest.target === 'fastmail' || props.configRequest.presetId === 'fastmail')

const effectiveCustomHost = computed(() => {
  if (isCustomCalDav.value) {
    const raw = calDavUrl.value.trim() || props.configRequest.calDavUrl || ''
    if (!raw) return props.configRequest.endpointHost || ''
    try {
      const parsed = new URL(raw)
      return parsed.port ? `${parsed.hostname}:${parsed.port}` : parsed.hostname
    } catch {
      return props.configRequest.endpointHost || raw
    }
  }
  const raw = imapEndpoint.value.trim() || props.configRequest.imapEndpoint || ''
  return raw || props.configRequest.endpointHost || ''
})

const passwordLabel = computed(() => (isFastmail.value || props.configRequest.presetId === 'icloud' ? 'App password' : 'Password / App password'))

const passwordPlaceholder = computed(() =>
  isFastmail.value
    ? 'Paste Fastmail app password'
    : props.configRequest.presetId === 'icloud'
      ? 'Paste iCloud app-specific password'
      : 'Paste password or app password',
)

const trustNote = computed(
  () =>
    props.configRequest.description ||
    `Credentials entered here are tested live and encrypted directly into your personal store — ${props.agentName} never sees your password.`,
)

const displayedError = computed(() => localError.value || props.error || null)

const waitingMessage = computed(() =>
  props.targetName
    ? `Waiting for ${props.targetName} to connect their account.`
    : 'Waiting for the requested person to connect their account.',
)

function onSubmit() {
  localError.value = null

  if (!accountAddress.value.trim()) {
    localError.value = 'Enter your email address or username.'
    return
  }

  if (!password.value.trim()) {
    localError.value = 'Enter your password or app password.'
    return
  }

  if (isCustomImap.value && !imapEndpoint.value.trim()) {
    localError.value = 'Enter the IMAP server host and port.'
    return
  }

  if (isCustomCalDav.value && !calDavUrl.value.trim()) {
    localError.value = 'Enter the CalDAV server URL.'
    return
  }

  emit('submit', {
    ...(label.value.trim() ? { label: label.value.trim() } : {}),
    accountAddress: accountAddress.value.trim(),
    password: password.value,
    ...(isCustomImap.value
      ? {
          imapEndpoint: imapEndpoint.value.trim(),
          imapUseTls: imapUseTls.value,
          ...(smtpEndpoint.value.trim()
            ? {
                smtpEndpoint: smtpEndpoint.value.trim(),
                smtpUseTls: smtpUseTls.value,
              }
            : {}),
        }
      : {}),
    ...(isCustomCalDav.value ? { calDavUrl: calDavUrl.value.trim() } : {}),
    ...(props.configRequest.offerCalDav ? { connectCalDav: connectCalDav.value } : {}),
    ...(isMailTarget.value ? { mailAccessMode: mailAccessMode.value } : {}),
  })
}
</script>

<template>
  <Alert
    data-mailcal-config-card
    :data-mailcal-config-target="configRequest.target"
    :data-mailcal-config-status="configRequest.status"
    class="mailcal-config-card flex min-w-0 flex-col gap-3 rounded-2xl border-notice-border bg-notice p-4 text-notice-foreground shadow-soft sm:p-5"
  >
    <div class="flex items-start gap-3">
      <span
        class="grid size-10 shrink-0 place-items-center rounded-xl bg-notice-strong/15 text-notice-strong"
        aria-hidden="true"
      >
        <Check v-if="configRequest.status === 'submitted'" class="size-5" />
        <Calendar v-else-if="configRequest.target === 'caldav'" class="size-5" />
        <Mail v-else class="size-5" />
      </span>
      <div class="flex min-w-0 flex-1 flex-col gap-1 pt-0.5">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <span class="inline-flex items-center gap-1.5 text-xs font-medium text-notice-foreground/75">
            <Lock class="size-3.5" aria-hidden="true" />
            <span data-mailcal-config-eyebrow>Personal · Encrypted Mail &amp; Calendar</span>
          </span>
          <div class="flex flex-wrap items-center gap-1.5">
            <Badge
              v-if="configRequest.isPinnedPreset"
              data-mailcal-config-preset-badge
              variant="outline"
              class="border-status-success/30 bg-status-success/10 text-status-success"
            >
              <ShieldCheck class="mr-1 size-3" aria-hidden="true" />
              Verified preset
            </Badge>
            <Badge
              v-if="configRequest.status === 'submitted'"
              data-mailcal-config-badge="submitted"
              variant="outline"
              class="border-status-success/30 bg-status-success/15 text-status-success"
            >
              ✓ Connected
            </Badge>
            <Badge
              v-else-if="configRequest.status === 'cancelled'"
              data-mailcal-config-badge="cancelled"
              variant="outline"
              class="border-muted-foreground/30 bg-muted/60 text-muted-foreground"
            >
              Cancelled
            </Badge>
            <Badge
              v-else
              data-mailcal-config-badge="pending"
              variant="outline"
              class="border-notice-border bg-card/70 text-notice-foreground"
            >
              Pending
            </Badge>
          </div>
        </div>
        <p data-mailcal-config-title class="text-[1.0625rem] leading-snug font-semibold break-words">
          {{ configRequest.title }}
        </p>
        <p data-mailcal-config-description class="text-sm leading-relaxed break-words text-notice-foreground/85">
          {{ trustNote }}
        </p>
      </div>
    </div>

    <!-- Custom-host warning badge (anti-phishing) -->
    <div
      v-if="isCustomEndpoint"
      data-mailcal-config-custom-warning
      class="flex items-start gap-2 rounded-xl border border-status-warning bg-status-warning/10 px-3 py-2 text-xs text-status-warning"
    >
      <AlertTriangle class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      <div class="min-w-0 break-words">
        <span class="font-semibold">
          {{ effectiveCustomHost ? `Custom host: ${effectiveCustomHost}` : 'Custom mail/calendar host' }}
        </span>
        <span class="ml-1 text-notice-foreground/85">
          — verify this server address before entering your password or app password.
        </span>
      </div>
    </div>

    <!-- Verified pinned preset endpoints summary -->
    <div
      v-else
      data-mailcal-config-pinned-endpoints
      class="flex flex-col gap-1 rounded-xl border border-notice-border/70 bg-card/70 px-3 py-2 text-xs text-card-foreground"
    >
      <div v-if="configRequest.imapEndpoint" class="flex flex-wrap items-center gap-1.5">
        <span class="font-medium text-muted-foreground">IMAP:</span>
        <code class="rounded-md bg-notice-strong/10 px-1.5 py-0.5 font-mono text-[0.85em] break-all">
          {{ configRequest.imapEndpoint }}
        </code>
        <span v-if="configRequest.smtpEndpoint" class="font-medium text-muted-foreground">SMTP:</span>
        <code
          v-if="configRequest.smtpEndpoint"
          class="rounded-md bg-notice-strong/10 px-1.5 py-0.5 font-mono text-[0.85em] break-all"
        >
          {{ configRequest.smtpEndpoint }}
        </code>
      </div>
      <div v-if="configRequest.calDavUrl && (configRequest.target === 'caldav' || connectCalDav)" class="flex flex-wrap items-center gap-1.5">
        <span class="font-medium text-muted-foreground">CalDAV:</span>
        <code class="rounded-md bg-notice-strong/10 px-1.5 py-0.5 font-mono text-[0.85em] break-all">
          {{ configRequest.calDavUrl }}
        </code>
      </div>
    </div>

    <form
      v-if="configRequest.status === 'pending' && configRequest.canSubmit"
      data-mailcal-config-form
      class="flex flex-col gap-3"
      @submit.prevent="onSubmit"
    >
      <!-- Custom IMAP/SMTP server fields -->
      <template v-if="isCustomImap">
        <div class="grid gap-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label :for="imapEndpointId">IMAP server (host:port)</Label>
            <Input
              :id="imapEndpointId"
              v-model="imapEndpoint"
              data-mailcal-config-input="imapEndpoint"
              type="text"
              autocomplete="off"
              placeholder="imap.example.com:993"
              :disabled="busy"
            />
            <div class="flex items-center gap-2 pt-0.5">
              <Checkbox
                :id="imapTlsId"
                :model-value="imapUseTls"
                data-mailcal-config-input="imapUseTls"
                :disabled="busy"
                @update:model-value="imapUseTls = Boolean($event)"
              />
              <Label :for="imapTlsId" class="cursor-pointer text-xs text-muted-foreground">
                Implicit TLS (993)
              </Label>
            </div>
          </div>

          <div class="flex flex-col gap-1.5">
            <Label :for="smtpEndpointId">SMTP server (optional)</Label>
            <Input
              :id="smtpEndpointId"
              v-model="smtpEndpoint"
              data-mailcal-config-input="smtpEndpoint"
              type="text"
              autocomplete="off"
              placeholder="smtp.example.com:465"
              :disabled="busy"
            />
            <div class="flex items-center gap-2 pt-0.5">
              <Checkbox
                :id="smtpTlsId"
                :model-value="smtpUseTls"
                data-mailcal-config-input="smtpUseTls"
                :disabled="busy"
                @update:model-value="smtpUseTls = Boolean($event)"
              />
              <Label :for="smtpTlsId" class="cursor-pointer text-xs text-muted-foreground">
                Implicit TLS (465)
              </Label>
            </div>
          </div>
        </div>
      </template>

      <!-- Custom CalDAV server URL -->
      <div v-if="isCustomCalDav" class="flex flex-col gap-1.5">
        <Label :for="calDavUrlId">CalDAV server URL</Label>
        <Input
          :id="calDavUrlId"
          v-model="calDavUrl"
          data-mailcal-config-input="calDavUrl"
          type="url"
          autocomplete="off"
          placeholder="https://caldav.example.com"
          :disabled="busy"
        />
      </div>

      <!-- Account address & label -->
      <div class="grid gap-3 sm:grid-cols-3">
        <div class="flex flex-col gap-1.5 sm:col-span-2">
          <Label :for="addressId">Email / username</Label>
          <Input
            :id="addressId"
            v-model="accountAddress"
            data-mailcal-config-input="accountAddress"
            type="text"
            autocomplete="username"
            :placeholder="isFastmail ? 'you@fastmail.com' : 'you@example.com'"
            :disabled="busy"
          />
        </div>
        <div class="flex flex-col gap-1.5">
          <Label :for="labelId">Account label</Label>
          <Input
            :id="labelId"
            v-model="label"
            data-mailcal-config-input="label"
            type="text"
            autocomplete="off"
            placeholder="personal"
            :disabled="busy"
          />
        </div>
      </div>

      <!-- Password / app password with visibility toggle -->
      <div class="flex flex-col gap-1.5">
        <Label :for="passwordId">{{ passwordLabel }}</Label>
        <SecretInput
          :id="passwordId"
          v-model="password"
          data-mailcal-config-input="password"
          autocomplete="off"
          :placeholder="passwordPlaceholder"
          show-label="Show password"
          hide-label="Hide password"
          :disabled="busy"
        />
      </div>

      <!-- Optional Fastmail CalDAV toggle (default ON for Fastmail) -->
      <div
        v-if="configRequest.offerCalDav"
        class="flex items-center gap-2.5 rounded-xl border border-notice-border/60 bg-card/60 px-3 py-2.5"
      >
        <Checkbox
          :id="connectCalDavId"
          :model-value="connectCalDav"
          data-mailcal-config-connect-caldav
          :disabled="busy"
          @update:model-value="connectCalDav = Boolean($event)"
        />
        <Label :for="connectCalDavId" class="cursor-pointer text-sm leading-snug">
          Also connect Fastmail CalDAV calendar
        </Label>
      </div>

      <!-- Mail access mode selector -->
      <div v-if="isMailTarget" class="flex flex-col gap-1.5">
        <span class="text-sm font-medium">Mail access mode</span>
        <div
          ref="accessModeGroup"
          data-mailcal-config-access-mode
          role="radiogroup"
          aria-label="Mail access mode"
          class="grid grid-cols-3 gap-2"
        >
          <Button
            v-for="(opt, idx) in accessModeOptions"
            :key="opt.value"
            type="button"
            size="sm"
            :variant="mailAccessMode === opt.value ? 'default' : 'outline'"
            :data-mailcal-config-mode="opt.value"
            :aria-checked="mailAccessMode === opt.value"
            :tabindex="mailAccessMode === opt.value ? 0 : -1"
            role="radio"
            class="min-h-10 text-xs sm:text-sm pointer-coarse:min-h-11"
            :disabled="busy"
            @click="mailAccessMode = opt.value"
            @keydown="onAccessModeKeydown($event, idx)"
          >
            {{ opt.label }}
          </Button>
        </div>
      </div>

      <p
        v-if="displayedError"
        data-mailcal-config-error
        role="alert"
        class="text-sm font-medium text-destructive"
      >
        {{ displayedError }}
      </p>

      <div class="flex flex-wrap items-center gap-2 pt-0.5">
        <Button data-mailcal-config-submit type="submit" size="lg" class="min-h-10" :disabled="busy">
          {{ busy ? 'Testing & Connecting…' : 'Test & Connect' }}
        </Button>
        <Button
          v-if="configRequest.canCancel"
          data-mailcal-config-cancel
          type="button"
          size="lg"
          variant="outline"
          class="min-h-10"
          :disabled="busy"
          @click="$emit('cancel')"
        >
          Cancel
        </Button>
      </div>
    </form>

    <div
      v-else-if="configRequest.status === 'pending'"
      class="flex flex-wrap items-center justify-between gap-2 text-sm text-notice-foreground/80"
    >
      <p data-mailcal-config-waiting>{{ waitingMessage }}</p>
      <Button
        v-if="configRequest.canCancel"
        data-mailcal-config-cancel
        type="button"
        size="sm"
        variant="outline"
        :disabled="busy"
        @click="$emit('cancel')"
      >
        Cancel
      </Button>
    </div>

    <p
      v-else-if="configRequest.status === 'submitted'"
      data-mailcal-config-outcome
      class="text-sm font-medium text-status-success"
    >
      ✓ {{ configRequest.outcomeSummary || 'Mail & calendar account connected.' }}
    </p>

    <p v-else-if="configRequest.status === 'cancelled'" data-mailcal-config-outcome class="flex items-center gap-1.5 text-sm text-muted-foreground">
      <X class="size-4 shrink-0" aria-hidden="true" />
      Setup request cancelled — no account was saved.
    </p>
  </Alert>
</template>
