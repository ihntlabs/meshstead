<script setup lang="ts">
import { computed, shallowRef, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import type { MailCalAccountInput, MailCalAccountKind, MailCalAccountView } from '../mailCalTypes'

const props = defineProps<{
  editing: MailCalAccountView | null
  busy: boolean
  error: string | null
  resetSeq: number
}>()

const emit = defineEmits<{
  save: [payload: { label: string; input: MailCalAccountInput }]
  cancel: []
}>()

const kindOptions: { id: MailCalAccountKind; label: string }[] = [
  { id: 'jmap', label: 'JMAP' },
  { id: 'imap', label: 'IMAP / SMTP' },
  { id: 'caldav', label: 'CalDAV' },
  { id: 'google', label: 'Google' },
]

const labelPattern = /^[a-z0-9][a-z0-9_-]{0,63}$/

const label = shallowRef('')
const kind = shallowRef<MailCalAccountKind>('jmap')
const accountAddress = shallowRef('')
const endpoint = shallowRef('')
const useTls = shallowRef(true)
const smtpEndpoint = shallowRef('')
const smtpUseTls = shallowRef(true)
const username = shallowRef('')
const password = shallowRef('')
const bearerToken = shallowRef('')
const clientId = shallowRef('')
const clientSecret = shallowRef('')
const refreshToken = shallowRef('')
const defaultCalendarId = shallowRef('')
const validationError = shallowRef<string | null>(null)

function clearSecrets() {
  password.value = ''
  bearerToken.value = ''
  clientSecret.value = ''
  refreshToken.value = ''
}

function resetAll() {
  label.value = ''
  kind.value = 'jmap'
  accountAddress.value = ''
  endpoint.value = ''
  useTls.value = true
  smtpEndpoint.value = ''
  smtpUseTls.value = true
  username.value = ''
  clientId.value = ''
  defaultCalendarId.value = ''
  validationError.value = null
  clearSecrets()
}

watch(
  () => props.editing,
  (acct) => {
    validationError.value = null
    clearSecrets()
    if (!acct) {
      resetAll()
      return
    }
    label.value = acct.label
    kind.value = acct.kind
    accountAddress.value = acct.accountAddress
    endpoint.value = acct.kind === 'google' ? '' : acct.endpoint
    useTls.value = acct.useTls
    smtpEndpoint.value = acct.smtpEndpoint ?? ''
    smtpUseTls.value = acct.smtpUseTls
    username.value = ''
    clientId.value = ''
    defaultCalendarId.value = acct.defaultCalendarId ?? ''
  },
  { immediate: true },
)

watch(
  () => props.resetSeq,
  () => {
    resetAll()
  },
)

const displayError = computed(() => validationError.value ?? props.error)
const isImap = computed(() => kind.value === 'imap')
const isGoogle = computed(() => kind.value === 'google')
const isCalDav = computed(() => kind.value === 'caldav')
const needsEndpoint = computed(() => kind.value !== 'google')

const endpointPlaceholder = computed(() => {
  if (kind.value === 'imap') return 'imap.example.com:993'
  if (kind.value === 'caldav') return 'https://caldav.example.com'
  return 'https://api.fastmail.com'
})

const endpointLabel = computed(() => (kind.value === 'imap' ? 'IMAP server (host:port)' : 'Server origin (URL)'))

function selectKind(next: MailCalAccountKind) {
  kind.value = next
  validationError.value = null
  clearSecrets()
}

function onSubmit() {
  if (props.busy) return
  validationError.value = null

  const normalizedLabel = (props.editing ? props.editing.label : label.value).trim().toLowerCase()
  if (!normalizedLabel || !labelPattern.test(normalizedLabel)) {
    validationError.value = 'Account label must be 1 to 64 lowercase letters, digits, hyphens, or underscores, starting with a letter or digit.'
    return
  }

  const trimmedAddress = accountAddress.value.trim()
  if (!trimmedAddress) {
    validationError.value = 'An account email address or username is required.'
    return
  }

  const trimmedEndpoint = endpoint.value.trim()
  if (needsEndpoint.value && !trimmedEndpoint) {
    validationError.value = kind.value === 'imap' ? 'Enter the IMAP server host and optional port.' : 'Enter the server URL.'
    return
  }

  const activeKind = kind.value
  const hasCred =
    activeKind === 'jmap'
      ? bearerToken.value.length > 0
      : activeKind === 'google'
        ? refreshToken.value.length > 0 || bearerToken.value.length > 0
        : password.value.length > 0
  if (!hasCred) {
    validationError.value =
      activeKind === 'jmap'
        ? 'Provide a bearer token.'
        : activeKind === 'google'
          ? 'Provide an OAuth refresh token or bearer token.'
          : 'Provide a password.'
    return
  }

  const input: MailCalAccountInput = {
    kind: activeKind,
    accountAddress: trimmedAddress,
    endpoint: needsEndpoint.value ? trimmedEndpoint : null,
    useTls: useTls.value,
    username: activeKind === 'imap' || activeKind === 'caldav' ? username.value.trim() || null : null,
    password: activeKind === 'imap' || activeKind === 'caldav' ? password.value || null : null,
    bearerToken: activeKind === 'jmap' || activeKind === 'google' ? bearerToken.value || null : null,
    refreshToken: activeKind === 'google' ? refreshToken.value || null : null,
    clientId: activeKind === 'google' ? clientId.value.trim() || null : null,
    clientSecret: activeKind === 'google' ? clientSecret.value || null : null,
    smtpEndpoint: activeKind === 'imap' ? smtpEndpoint.value.trim() || null : null,
    smtpUseTls: smtpUseTls.value,
    defaultCalendarId: activeKind === 'caldav' || activeKind === 'google' ? defaultCalendarId.value.trim() || null : null,
  }

  emit('save', { label: normalizedLabel, input })
}
</script>

<template>
  <Card data-mail-cal-form-card>
    <CardHeader>
      <CardTitle class="text-base">{{ editing ? `Edit account '${editing.label}'` : 'Connect a mail or calendar account' }}</CardTitle>
      <CardDescription>
        Your credentials are sealed on this server, never returned by the API, and only usable in private chats and personal arrival jobs.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <form class="flex flex-col gap-3" @submit.prevent="onSubmit">
        <p
          v-if="displayError"
          data-mail-cal-error
          role="alert"
          class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive"
        >
          {{ displayError }}
        </p>

        <p
          v-if="editing"
          data-mail-cal-edit-note
          class="rounded-xl border bg-muted/40 px-3 py-2 text-xs text-muted-foreground"
        >
          Credentials are write-only and never shown again. Enter your password or token to verify and save changes.
        </p>

        <div class="flex flex-col gap-1.5">
          <Label>Protocol</Label>
          <div class="flex flex-wrap gap-2">
            <Button
              v-for="opt in kindOptions"
              :key="opt.id"
              type="button"
              size="sm"
              :data-mail-cal-kind="opt.id"
              :variant="kind === opt.id ? 'default' : 'outline'"
              :disabled="busy || editing !== null"
              @click="selectKind(opt.id)"
            >
              {{ opt.label }}
            </Button>
          </div>
        </div>

        <div class="grid gap-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label for="mail-cal-label">Account label</Label>
            <Input
              id="mail-cal-label"
              v-model="label"
              data-mail-cal-label
              placeholder="personal"
              autocomplete="off"
              :disabled="busy || editing !== null"
              class="font-mono lowercase"
            />
          </div>
          <div class="flex flex-col gap-1.5">
            <Label for="mail-cal-address">Account email / username</Label>
            <Input
              id="mail-cal-address"
              v-model="accountAddress"
              data-mail-cal-address
              type="text"
              placeholder="alice@example.com"
              autocomplete="off"
              :disabled="busy"
            />
          </div>
        </div>

        <div v-if="needsEndpoint" class="flex flex-col gap-1.5">
          <Label for="mail-cal-endpoint">{{ endpointLabel }}</Label>
          <Input
            id="mail-cal-endpoint"
            v-model="endpoint"
            data-mail-cal-endpoint
            :placeholder="endpointPlaceholder"
            autocomplete="off"
            :disabled="busy"
          />
        </div>
        <p v-else class="text-xs text-muted-foreground">
          Connects via <code class="font-mono">https://gmail.googleapis.com:443</code> for Gmail and Google Calendar.
        </p>

        <template v-if="isImap">
          <label class="flex cursor-pointer items-center gap-2 text-sm">
            <input
              v-model="useTls"
              type="checkbox"
              data-mail-cal-use-tls
              :disabled="busy"
              class="size-4 shrink-0 rounded border-input accent-primary"
            />
            <span>Use implicit TLS for IMAP (port 993; uncheck for STARTTLS on 143)</span>
          </label>

          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label for="mail-cal-username">IMAP username (optional)</Label>
              <Input
                id="mail-cal-username"
                v-model="username"
                data-mail-cal-username
                placeholder="Defaults to account address"
                autocomplete="off"
                :disabled="busy"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label for="mail-cal-password">Password / app password</Label>
              <Input
                id="mail-cal-password"
                v-model="password"
                data-mail-cal-password
                type="password"
                autocomplete="off"
                placeholder="••••••••"
                :disabled="busy"
              />
            </div>
          </div>

          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label for="mail-cal-smtp-endpoint">SMTP server (optional host:port)</Label>
              <Input
                id="mail-cal-smtp-endpoint"
                v-model="smtpEndpoint"
                data-mail-cal-smtp-endpoint
                placeholder="smtp.example.com:465"
                autocomplete="off"
                :disabled="busy"
              />
            </div>
            <label class="flex cursor-pointer items-center gap-2 self-end pb-2 text-sm">
              <input
                v-model="smtpUseTls"
                type="checkbox"
                data-mail-cal-smtp-use-tls
                :disabled="busy"
                class="size-4 shrink-0 rounded border-input accent-primary"
              />
              <span>Implicit TLS for SMTP (465 vs STARTTLS 587)</span>
            </label>
          </div>
        </template>

        <template v-else-if="kind === 'jmap'">
          <div class="flex flex-col gap-1.5">
            <Label for="mail-cal-bearer">Bearer / API token</Label>
            <Input
              id="mail-cal-bearer"
              v-model="bearerToken"
              data-mail-cal-bearer-token
              type="password"
              autocomplete="off"
              placeholder="••••••••"
              :disabled="busy"
            />
          </div>
        </template>

        <template v-else-if="isCalDav">
          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label for="mail-cal-username">Username (optional)</Label>
              <Input
                id="mail-cal-username"
                v-model="username"
                data-mail-cal-username
                placeholder="Defaults to account address"
                autocomplete="off"
                :disabled="busy"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label for="mail-cal-password">Password / app password</Label>
              <Input
                id="mail-cal-password"
                v-model="password"
                data-mail-cal-password
                type="password"
                autocomplete="off"
                placeholder="••••••••"
                :disabled="busy"
              />
            </div>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label for="mail-cal-calendar-id">Default calendar path / ID (optional)</Label>
            <Input
              id="mail-cal-calendar-id"
              v-model="defaultCalendarId"
              data-mail-cal-default-calendar
              placeholder="/calendars/alice/default/"
              autocomplete="off"
              :disabled="busy"
            />
          </div>
        </template>

        <template v-else-if="isGoogle">
          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label for="mail-cal-client-id">OAuth Client ID</Label>
              <Input
                id="mail-cal-client-id"
                v-model="clientId"
                data-mail-cal-client-id
                placeholder="123456.apps.googleusercontent.com"
                autocomplete="off"
                :disabled="busy"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label for="mail-cal-client-secret">OAuth Client Secret</Label>
              <Input
                id="mail-cal-client-secret"
                v-model="clientSecret"
                data-mail-cal-client-secret
                type="password"
                autocomplete="off"
                placeholder="••••••••"
                :disabled="busy"
              />
            </div>
          </div>
          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label for="mail-cal-refresh-token">OAuth Refresh Token</Label>
              <Input
                id="mail-cal-refresh-token"
                v-model="refreshToken"
                data-mail-cal-refresh-token
                type="password"
                autocomplete="off"
                placeholder="••••••••"
                :disabled="busy"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label for="mail-cal-bearer">Access / Bearer Token (optional)</Label>
              <Input
                id="mail-cal-bearer"
                v-model="bearerToken"
                data-mail-cal-bearer-token
                type="password"
                autocomplete="off"
                placeholder="••••••••"
                :disabled="busy"
              />
            </div>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label for="mail-cal-calendar-id">Default calendar ID (optional)</Label>
            <Input
              id="mail-cal-calendar-id"
              v-model="defaultCalendarId"
              data-mail-cal-default-calendar
              placeholder="primary"
              autocomplete="off"
              :disabled="busy"
            />
          </div>
        </template>

        <div class="flex flex-wrap gap-2 pt-1">
          <Button type="submit" data-mail-cal-save :disabled="busy">
            {{ editing ? 'Save changes' : 'Connect account' }}
          </Button>
          <Button v-if="editing" type="button" variant="outline" data-mail-cal-cancel :disabled="busy" @click="emit('cancel')">
            Cancel
          </Button>
        </div>
      </form>
    </CardContent>
  </Card>
</template>
