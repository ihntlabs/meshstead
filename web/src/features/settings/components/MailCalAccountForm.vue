<script setup lang="ts">
import { computed, shallowRef, useId, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { AdminMailCalAccountInput, MailAccessMode, MailCalAccountInput, MailCalAccountKind, MailCalAccountView } from '../mailCalTypes'

const props = withDefaults(
  defineProps<{
    editing: MailCalAccountView | null
    busy: boolean
    error: string | null
    resetSeq: number
    mode?: 'personal' | 'admin'
    agents?: { id: string; displayName: string }[]
    googleOAuthEnabled?: boolean
    isAdmin?: boolean
  }>(),
  {
    mode: 'personal',
    agents: () => [],
    googleOAuthEnabled: false,
    isAdmin: false,
  },
)

const emit = defineEmits<{
  save: [payload: { label: string; input: MailCalAccountInput }]
  saveAdmin: [payload: { label: string; input: AdminMailCalAccountInput }]
  startGoogleOAuth: [payload: {
    scope: 'personal' | 'org' | 'agent'
    agentId?: string | null
    label?: string | null
    mailAccessMode: MailAccessMode
    includeMail: boolean
    includeCalendar: boolean
    allowInSharedRoomsWithApproval: boolean
    defaultCalendarId?: string | null
  }]
  cancel: []
}>()

const kindOptions: { id: MailCalAccountKind; label: string }[] = [
  { id: 'jmap', label: 'JMAP' },
  { id: 'imap', label: 'IMAP / SMTP' },
  { id: 'caldav', label: 'CalDAV' },
  { id: 'google', label: 'Google' },
]

const idPrefix = useId()
const labelPattern = /^[a-z0-9][a-z0-9_-]{0,63}$/

const scope = shallowRef<'org' | 'agent'>('org')
const agentId = shallowRef('')
const allowInSharedRoomsWithApproval = shallowRef(false)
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
const mailAccessMode = shallowRef<MailAccessMode>('full')
const includeMail = shallowRef(true)
const includeCalendar = shallowRef(true)
const validationError = shallowRef<string | null>(null)

function clearSecrets() {
  password.value = ''
  bearerToken.value = ''
  clientSecret.value = ''
  refreshToken.value = ''
}

function resetAll() {
  scope.value = 'org'
  agentId.value = props.agents[0]?.id ?? ''
  allowInSharedRoomsWithApproval.value = false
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
  mailAccessMode.value = 'full'
  includeMail.value = true
  includeCalendar.value = true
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
    scope.value = acct.scope === 'agent' ? 'agent' : 'org'
    agentId.value = acct.agentId ?? props.agents[0]?.id ?? ''
    allowInSharedRoomsWithApproval.value = acct.allowInSharedRoomsWithApproval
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
    mailAccessMode.value = acct.mailAccessMode ?? 'full'
    includeMail.value = acct.supportsMail
    includeCalendar.value = acct.supportsCalendar
  },
  { immediate: true },
)

watch(
  () => props.agents,
  (list) => {
    if (props.mode === 'admin' && !props.editing && !agentId.value && list.length > 0) {
      agentId.value = list[0]!.id
    }
  },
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

  if (props.mode === 'admin' && scope.value === 'agent' && !agentId.value.trim()) {
    validationError.value = 'Select an agent for this mailbox.'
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
    ...(activeKind !== 'caldav' ? { mailAccessMode: mailAccessMode.value } : {}),
    ...(props.mode === 'personal' ? { allowInSharedRoomsWithApproval: allowInSharedRoomsWithApproval.value } : {}),
  }

  if (props.mode === 'admin') {
    emit('saveAdmin', {
      label: normalizedLabel,
      input: {
        ...input,
        scope: scope.value,
        agentId: scope.value === 'agent' ? agentId.value.trim() : null,
      },
    })
    return
  }

  emit('save', { label: normalizedLabel, input })
}

function handleGoogleOAuth() {
  validationError.value = null
  const rawLabel = label.value.trim()
  if (rawLabel && !labelPattern.test(rawLabel.toLowerCase())) {
    validationError.value = 'Account label must be 1–64 lowercase letters, digits, hyphens, or underscores.'
    return
  }
  if (!includeMail.value && !includeCalendar.value) {
    validationError.value = 'Select at least Mail or Calendar access.'
    return
  }
  if (props.mode === 'admin' && scope.value === 'agent' && !agentId.value.trim()) {
    validationError.value = 'Select an agent for this mailbox.'
    return
  }
  emit('startGoogleOAuth', {
    scope: props.mode === 'admin' ? scope.value : 'personal',
    agentId: props.mode === 'admin' && scope.value === 'agent' ? agentId.value.trim() : null,
    label: rawLabel ? rawLabel.toLowerCase() : null,
    mailAccessMode: mailAccessMode.value,
    includeMail: includeMail.value,
    includeCalendar: includeCalendar.value,
    allowInSharedRoomsWithApproval: props.mode === 'personal' ? allowInSharedRoomsWithApproval.value : false,
    defaultCalendarId: defaultCalendarId.value.trim() || null,
  })
}
</script>

<template>
  <Card data-mail-cal-form-card>
    <CardHeader>
      <CardTitle class="text-base">
        {{
          editing
            ? `Edit account '${editing.label}'`
            : mode === 'admin'
              ? 'Connect an organization or agent account'
              : 'Connect a personal mail or calendar account'
        }}
      </CardTitle>
      <CardDescription>
        <template v-if="mode === 'admin'">
          Organization accounts are usable by any member across chats. Agent mailboxes are usable exclusively by that agent.
        </template>
        <template v-else>
          Credentials are encrypted on this server and usable in private threads and personal arrival jobs (or shared rooms if enabled with approval).
        </template>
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

        <div v-if="mode === 'admin'" class="flex flex-col gap-2">
          <div class="flex flex-col gap-1.5">
            <Label>Account scope</Label>
            <div class="flex flex-wrap gap-2">
              <Button
                type="button"
                size="sm"
                data-mail-cal-scope="org"
                :variant="scope === 'org' ? 'default' : 'outline'"
                :disabled="busy || editing !== null"
                @click="scope = 'org'"
              >
                Organization
              </Button>
              <Button
                type="button"
                size="sm"
                data-mail-cal-scope="agent"
                :variant="scope === 'agent' ? 'default' : 'outline'"
                :disabled="busy || editing !== null"
                @click="scope = 'agent'"
              >
                Agent mailbox
              </Button>
            </div>
          </div>

          <div v-if="scope === 'agent'" class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-agent-select`">Owning agent</Label>
            <Select v-model="agentId" :disabled="busy || editing !== null || agents.length === 0">
              <SelectTrigger
                :id="`${idPrefix}-agent-select`"
                data-mail-cal-agent-select
                class="w-full"
              >
                <SelectValue placeholder="No agents available" />
              </SelectTrigger>
              <SelectContent>
                <SelectItem v-for="a in agents" :key="a.id" :value="a.id">
                  {{ a.displayName }} ({{ a.id }})
                </SelectItem>
              </SelectContent>
            </Select>
          </div>
        </div>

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
            <Label :for="`${idPrefix}-label`">Account label</Label>
            <Input
              :id="`${idPrefix}-label`"
              v-model="label"
              data-mail-cal-label
              placeholder="personal"
              autocomplete="off"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              :disabled="busy || editing !== null"
              class="font-mono lowercase"
            />
          </div>
          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-address`">Account email / username</Label>
            <Input
              :id="`${idPrefix}-address`"
              v-model="accountAddress"
              data-mail-cal-address
              type="text"
              placeholder="alice@example.com"
              autocomplete="off"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              :disabled="busy"
            />
          </div>
        </div>

        <div v-if="needsEndpoint" class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-endpoint`">{{ endpointLabel }}</Label>
          <Input
            :id="`${idPrefix}-endpoint`"
            v-model="endpoint"
            data-mail-cal-endpoint
            :placeholder="endpointPlaceholder"
            autocomplete="off"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            :disabled="busy"
          />
        </div>
        <p v-else class="text-xs text-muted-foreground">
          Connects via <code class="font-mono">https://gmail.googleapis.com:443</code> for Gmail and Google Calendar.
        </p>

        <template v-if="isImap">
          <div class="flex items-center gap-2 text-sm">
            <Checkbox
              :id="`${idPrefix}-use-tls`"
              :model-value="useTls"
              data-mail-cal-use-tls
              :disabled="busy"
              @update:model-value="(v) => { useTls = v === true }"
            />
            <Label :for="`${idPrefix}-use-tls`" class="cursor-pointer font-normal">
              Use implicit TLS for IMAP (port 993; uncheck for STARTTLS on 143)
            </Label>
          </div>

          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-username`">IMAP username (optional)</Label>
              <Input
                :id="`${idPrefix}-username`"
                v-model="username"
                data-mail-cal-username
                placeholder="Defaults to account address"
                autocomplete="off"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                :disabled="busy"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-password`">Password / app password</Label>
              <SecretInput
                :id="`${idPrefix}-password`"
                v-model="password"
                data-mail-cal-password
                autocomplete="off"
                placeholder="••••••••"
                :disabled="busy"
              />
            </div>
          </div>

          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-smtp-endpoint`">SMTP server (optional host:port)</Label>
              <Input
                :id="`${idPrefix}-smtp-endpoint`"
                v-model="smtpEndpoint"
                data-mail-cal-smtp-endpoint
                placeholder="smtp.example.com:465"
                autocomplete="off"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                :disabled="busy"
              />
            </div>
            <div class="flex items-center gap-2 self-end pb-2 text-sm">
              <Checkbox
                :id="`${idPrefix}-smtp-use-tls`"
                :model-value="smtpUseTls"
                data-mail-cal-smtp-use-tls
                :disabled="busy"
                @update:model-value="(v) => { smtpUseTls = v === true }"
              />
              <Label :for="`${idPrefix}-smtp-use-tls`" class="cursor-pointer font-normal">
                Implicit TLS for SMTP (465 vs STARTTLS 587)
              </Label>
            </div>
          </div>
        </template>

        <template v-else-if="kind === 'jmap'">
          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-bearer`">Bearer / API token</Label>
            <SecretInput
              :id="`${idPrefix}-bearer`"
              v-model="bearerToken"
              data-mail-cal-bearer-token
              autocomplete="off"
              placeholder="••••••••"
              :disabled="busy"
            />
          </div>
        </template>

        <template v-else-if="isCalDav">
          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-username`">Username (optional)</Label>
              <Input
                :id="`${idPrefix}-username`"
                v-model="username"
                data-mail-cal-username
                placeholder="Defaults to account address"
                autocomplete="off"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                :disabled="busy"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-password`">Password / app password</Label>
              <SecretInput
                :id="`${idPrefix}-password`"
                v-model="password"
                data-mail-cal-password
                autocomplete="off"
                placeholder="••••••••"
                :disabled="busy"
              />
            </div>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-calendar-id`">Default calendar path / ID (optional)</Label>
            <Input
              :id="`${idPrefix}-calendar-id`"
              v-model="defaultCalendarId"
              data-mail-cal-default-calendar
              placeholder="/calendars/alice/default/"
              autocomplete="off"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              :disabled="busy"
            />
          </div>
        </template>

        <template v-else-if="isGoogle">
          <div v-if="googleOAuthEnabled" class="flex flex-col gap-3 rounded-xl border border-border bg-muted/30 p-3.5">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div class="flex flex-col gap-0.5">
                <span class="text-sm font-medium">One-click Google sign-in</span>
                <span class="text-xs text-muted-foreground">Connect Gmail and Google Calendar via Google OAuth.</span>
              </div>
              <Button type="button" data-google-oauth-connect :disabled="busy" @click="handleGoogleOAuth">
                Connect with Google
              </Button>
            </div>
            <div class="flex flex-wrap gap-4 text-xs">
              <div class="flex items-center gap-1.5">
                <Checkbox
                  :id="`${idPrefix}-include-mail`"
                  :model-value="includeMail"
                  :disabled="busy"
                  @update:model-value="(v) => { includeMail = v === true }"
                />
                <Label :for="`${idPrefix}-include-mail`" class="cursor-pointer text-xs font-normal">Gmail</Label>
              </div>
              <div class="flex items-center gap-1.5">
                <Checkbox
                  :id="`${idPrefix}-include-calendar`"
                  :model-value="includeCalendar"
                  :disabled="busy"
                  @update:model-value="(v) => { includeCalendar = v === true }"
                />
                <Label :for="`${idPrefix}-include-calendar`" class="cursor-pointer text-xs font-normal">Google Calendar</Label>
              </div>
            </div>
          </div>
          <p v-else-if="isAdmin" class="text-xs text-muted-foreground">
            Tip: configure Google OAuth in
            <RouterLink to="/admin/integrations?tab=oauth" class="text-primary underline underline-offset-2">Integrations &amp; Bots → OAuth apps</RouterLink>
            to enable one-click Google sign-in for everyone.
          </p>

          <details :open="!googleOAuthEnabled" class="rounded-xl border border-border p-3">
            <summary class="cursor-pointer text-xs font-medium text-muted-foreground select-none">
              {{ googleOAuthEnabled ? 'Manual OAuth credentials (advanced)' : 'OAuth credentials' }}
            </summary>
            <div class="mt-3 flex flex-col gap-3">
              <div class="grid gap-3 sm:grid-cols-2">
                <div class="flex flex-col gap-1.5">
                  <Label :for="`${idPrefix}-client-id`">OAuth Client ID</Label>
                  <Input
                    :id="`${idPrefix}-client-id`"
                    v-model="clientId"
                    data-mail-cal-client-id
                    placeholder="123456.apps.googleusercontent.com"
                    autocomplete="off"
                    autocorrect="off"
                    autocapitalize="none"
                    spellcheck="false"
                    :disabled="busy"
                  />
                </div>
                <div class="flex flex-col gap-1.5">
                  <Label :for="`${idPrefix}-client-secret`">OAuth Client Secret</Label>
                  <SecretInput
                    :id="`${idPrefix}-client-secret`"
                    v-model="clientSecret"
                    data-mail-cal-client-secret
                    autocomplete="off"
                    placeholder="••••••••"
                    :disabled="busy"
                  />
                </div>
              </div>
              <div class="grid gap-3 sm:grid-cols-2">
                <div class="flex flex-col gap-1.5">
                  <Label :for="`${idPrefix}-refresh-token`">OAuth Refresh Token</Label>
                  <SecretInput
                    :id="`${idPrefix}-refresh-token`"
                    v-model="refreshToken"
                    data-mail-cal-refresh-token
                    autocomplete="off"
                    placeholder="••••••••"
                    :disabled="busy"
                  />
                </div>
                <div class="flex flex-col gap-1.5">
                  <Label :for="`${idPrefix}-bearer`">Access / Bearer Token (optional)</Label>
                  <SecretInput
                    :id="`${idPrefix}-bearer`"
                    v-model="bearerToken"
                    data-mail-cal-bearer-token
                    autocomplete="off"
                    placeholder="••••••••"
                    :disabled="busy"
                  />
                </div>
              </div>
              <div class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-calendar-id`">Default calendar ID (optional)</Label>
                <Input
                  :id="`${idPrefix}-calendar-id`"
                  v-model="defaultCalendarId"
                  data-mail-cal-default-calendar
                  placeholder="primary"
                  autocomplete="off"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  :disabled="busy"
                />
              </div>
            </div>
          </details>
        </template>

        <div v-if="kind !== 'caldav'" class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-access-mode`">Mail access mode</Label>
          <Select v-model="mailAccessMode" :disabled="busy">
            <SelectTrigger
              :id="`${idPrefix}-access-mode`"
              data-mail-cal-access-mode-select
              class="w-full"
            >
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="full">Full (read, draft, and send with approval)</SelectItem>
              <SelectItem value="draft_only">Draft-only (read and create drafts; sending disabled)</SelectItem>
              <SelectItem value="read_only">Read-only (search and read only; drafts &amp; sending disabled)</SelectItem>
            </SelectContent>
          </Select>
        </div>

        <div v-if="mode === 'personal'" class="flex items-start gap-2 rounded-xl border bg-muted/30 px-3 py-2.5 text-sm">
          <Checkbox
            :id="`${idPrefix}-shared-rooms-approval`"
            :model-value="allowInSharedRoomsWithApproval"
            data-mail-cal-shared-rooms-approval
            :disabled="busy"
            class="mt-0.5"
            @update:model-value="(v) => { allowInSharedRoomsWithApproval = v === true }"
          />
          <Label :for="`${idPrefix}-shared-rooms-approval`" class="flex cursor-pointer flex-col items-start gap-0.5 font-normal">
            <span class="font-medium">Allow in shared rooms (with my approval)</span>
            <span class="text-xs text-muted-foreground">
              When enabled, agents can use this account when you ask in a shared room, and every read or write will pause for your approval prompt.
            </span>
          </Label>
        </div>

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
