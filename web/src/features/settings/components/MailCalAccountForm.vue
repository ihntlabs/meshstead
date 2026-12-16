<script setup lang="ts">
import { ChevronRight } from '@lucide/vue'
import { computed, reactive, shallowRef, useId, watch } from 'vue'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { AdminMailCalAccountInput, MailCalAccountInput, MailCalAccountKind, MailCalAccountView } from '../mailCalTypes'
import {
  applyProviderPresetToState,
  buildGoogleOAuthPayload,
  buildMailCalSavePayload,
  clearMailCalSecrets,
  createInitialMailCalState,
  CUSTOM_PROTOCOL_OPTIONS,
  endpointLabelForKind,
  endpointPlaceholderForKind,
  getProviderPreset,
  type GoogleOAuthStartPayload,
  MAIL_CAL_PROVIDER_PRESETS,
  type MailCalProviderPresetId,
  syncMailCalStateFromAccount,
} from './mailCalPresets'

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
  { mode: 'personal', agents: () => [], googleOAuthEnabled: false, isAdmin: false },
)

const emit = defineEmits<{
  save: [payload: { label: string; input: MailCalAccountInput }]
  saveAdmin: [payload: { label: string; input: AdminMailCalAccountInput }]
  startGoogleOAuth: [payload: GoogleOAuthStartPayload]
  cancel: []
}>()

const idPrefix = useId()
const form = reactive(createInitialMailCalState(props.agents[0]?.id ?? ''))
const validationError = shallowRef<string | null>(null)

function resetAll() {
  Object.assign(form, createInitialMailCalState(props.agents[0]?.id ?? ''))
  validationError.value = null
}

watch(
  () => props.editing,
  (acct, prev) => {
    validationError.value = null
    clearMailCalSecrets(form)
    if (!acct) { resetAll(); return }
    syncMailCalStateFromAccount(form, acct, prev?.id === acct.id, props.agents[0]?.id ?? '')
  },
  { immediate: true },
)

watch(() => props.agents, (list) => {
  if (props.mode === 'admin' && !props.editing && !form.agentId && list.length > 0) form.agentId = list[0]!.id
})
watch(() => props.resetSeq, () => { resetAll() })

const activePreset = computed(() => getProviderPreset(form.provider))
const displayError = computed(() => validationError.value ?? props.error)
const isImap = computed(() => form.kind === 'imap')
const isGoogle = computed(() => form.kind === 'google')
const isCalDav = computed(() => form.kind === 'caldav')
const isGoogleOAuthOnly = computed(() => isGoogle.value && props.googleOAuthEnabled && !props.editing)

function selectProvider(id: MailCalProviderPresetId) {
  applyProviderPresetToState(form, id)
  validationError.value = null
  clearMailCalSecrets(form)
}

function selectCustomKind(next: MailCalAccountKind) {
  form.kind = next
  validationError.value = null
  clearMailCalSecrets(form)
}

function onSubmit() {
  if (props.busy) return
  validationError.value = null
  const result = buildMailCalSavePayload({ ...form, mode: props.mode, editing: props.editing })
  if ('error' in result) { validationError.value = result.error; return }
  if (props.mode === 'admin' && result.adminInput) emit('saveAdmin', { label: result.label, input: result.adminInput })
  else emit('save', { label: result.label, input: result.input })
}

function handleGoogleOAuth() {
  validationError.value = null
  const result = buildGoogleOAuthPayload({ ...form, mode: props.mode })
  if ('error' in result) { validationError.value = result.error; return }
  emit('startGoogleOAuth', result.payload)
}
</script>

<template>
  <Card data-mail-cal-form-card>
    <CardHeader>
      <CardTitle class="text-base">
        {{ editing ? `Edit account '${editing.label}'` : mode === 'admin' ? 'Connect an organization or agent account' : 'Connect a personal mail or calendar account' }}
      </CardTitle>
      <CardDescription>
        {{ mode === 'admin'
          ? 'Organization accounts are usable by any member across chats. Agent mailboxes are usable exclusively by that agent.'
          : 'Credentials are encrypted on this server and usable in private threads and personal arrival jobs (or shared rooms if enabled with approval).' }}
      </CardDescription>
    </CardHeader>
    <CardContent>
      <form class="flex flex-col gap-3" @submit.prevent="onSubmit">
        <p v-if="displayError" data-mail-cal-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive">{{ displayError }}</p>
        <p v-if="editing" data-mail-cal-edit-note class="rounded-xl border bg-muted/40 px-3 py-2 text-xs text-muted-foreground">
          Credentials are write-only and never shown again. Enter your password or token to verify and save changes.
        </p>

        <div v-if="mode === 'admin'" class="flex flex-col gap-2">
          <div class="flex flex-col gap-1.5">
            <Label>Account scope</Label>
            <div class="flex flex-wrap gap-2">
              <Button type="button" size="sm" data-mail-cal-scope="org" class="pointer-coarse:min-h-11" :variant="form.scope === 'org' ? 'default' : 'outline'" :disabled="busy || editing !== null" @click="form.scope = 'org'">Organization</Button>
              <Button type="button" size="sm" data-mail-cal-scope="agent" class="pointer-coarse:min-h-11" :variant="form.scope === 'agent' ? 'default' : 'outline'" :disabled="busy || editing !== null" @click="form.scope = 'agent'">Agent mailbox</Button>
            </div>
          </div>
          <div v-if="form.scope === 'agent'" class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-agent-select`">Owning agent</Label>
            <Select v-model="form.agentId" :disabled="busy || editing !== null || agents.length === 0">
              <SelectTrigger :id="`${idPrefix}-agent-select`" data-mail-cal-agent-select class="w-full"><SelectValue placeholder="No agents available" /></SelectTrigger>
              <SelectContent>
                <SelectItem v-for="a in agents" :key="a.id" :value="a.id">{{ a.displayName }} ({{ a.id }})</SelectItem>
              </SelectContent>
            </Select>
          </div>
        </div>

        <div class="flex flex-col gap-1.5">
          <Label>Provider</Label>
          <div class="flex flex-wrap gap-2">
            <Button v-for="p in MAIL_CAL_PROVIDER_PRESETS" :key="p.id" type="button" size="sm" class="pointer-coarse:min-h-11" :data-mail-cal-provider="p.id" :variant="form.provider === p.id ? 'default' : 'outline'" :disabled="busy || editing !== null" @click="selectProvider(p.id)">
              {{ p.label }}
            </Button>
          </div>
        </div>

        <div v-if="form.provider === 'custom'" class="flex flex-col gap-1.5">
          <Label>Protocol</Label>
          <div class="flex flex-wrap gap-2">
            <Button v-for="opt in CUSTOM_PROTOCOL_OPTIONS" :key="opt.id" type="button" size="sm" class="pointer-coarse:min-h-11" :data-mail-cal-kind="opt.id" :variant="form.kind === opt.id ? 'default' : 'outline'" :disabled="busy || editing !== null" @click="selectCustomKind(opt.id)">
              {{ opt.label }}
            </Button>
          </div>
        </div>

        <div :class="!isGoogle ? 'grid gap-3 sm:grid-cols-2' : 'flex flex-col gap-1.5'">
          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-label`">{{ isGoogleOAuthOnly ? 'Account label (optional)' : 'Account label' }}</Label>
            <Input :id="`${idPrefix}-label`" v-model="form.label" data-mail-cal-label :placeholder="activePreset.defaultLabel" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy || editing !== null" class="font-mono lowercase" />
          </div>
          <div v-if="!isGoogle" class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-address`">Account email / username</Label>
            <Input :id="`${idPrefix}-address`" v-model="form.accountAddress" data-mail-cal-address type="text" :placeholder="activePreset.addressPlaceholder" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
          </div>
        </div>

        <template v-if="isGoogle">
          <div v-if="googleOAuthEnabled" class="flex flex-col gap-3 rounded-xl border border-border bg-muted/30 p-3.5">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div class="flex flex-col gap-0.5">
                <span class="text-sm font-medium">One-click Google sign-in</span>
                <span class="text-xs text-muted-foreground">Connect Gmail and Google Calendar via Google OAuth.</span>
              </div>
              <Button type="button" data-google-oauth-connect class="pointer-coarse:min-h-11" :disabled="busy" @click="handleGoogleOAuth">Connect with Google</Button>
            </div>
            <div class="flex flex-wrap gap-4 text-xs">
              <div class="flex items-center gap-1.5">
                <Checkbox :id="`${idPrefix}-include-mail`" :model-value="form.includeMail" :disabled="busy" @update:model-value="(v) => { form.includeMail = v === true }" />
                <Label :for="`${idPrefix}-include-mail`" class="cursor-pointer text-xs font-normal">Gmail</Label>
              </div>
              <div class="flex items-center gap-1.5">
                <Checkbox :id="`${idPrefix}-include-calendar`" :model-value="form.includeCalendar" :disabled="busy" @update:model-value="(v) => { form.includeCalendar = v === true }" />
                <Label :for="`${idPrefix}-include-calendar`" class="cursor-pointer text-xs font-normal">Google Calendar</Label>
              </div>
            </div>
          </div>
          <div v-else data-google-oauth-notice class="rounded-xl border border-border bg-muted/30 px-3.5 py-2.5 text-sm text-muted-foreground">
            <template v-if="isAdmin">
              Configure Google OAuth under <RouterLink to="/admin/integrations?tab=oauth" class="font-medium text-primary underline underline-offset-2">Organization → Integrations &amp; Bots → OAuth apps</RouterLink> to enable one-click Google sign-in.
            </template>
            <template v-else>
              Ask an organization administrator to configure Google OAuth under <span class="font-medium text-foreground">Organization → Integrations &amp; Bots → OAuth apps</span>.
            </template>
          </div>

          <details v-if="!isGoogleOAuthOnly" data-google-manual-oauth :open="Boolean(editing)" class="group rounded-xl border border-border p-3">
            <summary class="flex cursor-pointer list-none items-center gap-1.5 text-xs font-medium text-muted-foreground select-none pointer-coarse:min-h-11 [&::-webkit-details-marker]:hidden">
              <ChevronRight class="size-3.5 shrink-0 transition-transform group-open:rotate-90" aria-hidden="true" />
              Manual OAuth credentials (advanced)
            </summary>
            <div class="mt-3 flex flex-col gap-3">
              <div class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-google-address`">Account email / username</Label>
                <Input :id="`${idPrefix}-google-address`" v-model="form.accountAddress" data-mail-cal-address type="text" placeholder="alice@gmail.com" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
              </div>
              <div class="grid gap-3 sm:grid-cols-2">
                <div class="flex flex-col gap-1.5">
                  <Label :for="`${idPrefix}-client-id`">OAuth Client ID</Label>
                  <Input :id="`${idPrefix}-client-id`" v-model="form.clientId" data-mail-cal-client-id placeholder="123456.apps.googleusercontent.com" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
                </div>
                <div class="flex flex-col gap-1.5">
                  <Label :for="`${idPrefix}-client-secret`">OAuth Client Secret</Label>
                  <SecretInput :id="`${idPrefix}-client-secret`" v-model="form.clientSecret" data-mail-cal-client-secret autocomplete="off" placeholder="••••••••" :disabled="busy" />
                </div>
              </div>
              <div class="grid gap-3 sm:grid-cols-2">
                <div class="flex flex-col gap-1.5">
                  <Label :for="`${idPrefix}-refresh-token`">OAuth Refresh Token</Label>
                  <SecretInput :id="`${idPrefix}-refresh-token`" v-model="form.refreshToken" data-mail-cal-refresh-token autocomplete="off" placeholder="••••••••" :disabled="busy" />
                </div>
                <div class="flex flex-col gap-1.5">
                  <Label :for="`${idPrefix}-google-bearer`">Access / Bearer Token (optional)</Label>
                  <SecretInput :id="`${idPrefix}-google-bearer`" v-model="form.bearerToken" data-mail-cal-bearer-token autocomplete="off" placeholder="••••••••" :disabled="busy" />
                </div>
              </div>
              <div class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-google-calendar-id`">Default calendar ID (optional)</Label>
                <Input :id="`${idPrefix}-google-calendar-id`" v-model="form.defaultCalendarId" data-mail-cal-default-calendar placeholder="primary" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
              </div>
              <div class="flex flex-wrap gap-2 pt-1">
                <Button type="submit" data-mail-cal-save class="pointer-coarse:min-h-11" :disabled="busy">{{ editing ? 'Save changes' : 'Connect account' }}</Button>
                <Button v-if="editing" type="button" variant="outline" data-mail-cal-cancel class="pointer-coarse:min-h-11" :disabled="busy" @click="emit('cancel')">Cancel</Button>
              </div>
            </div>
          </details>
        </template>

        <template v-else>
          <div v-if="form.provider === 'custom'" class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-endpoint`">{{ endpointLabelForKind(form.kind) }}</Label>
            <Input :id="`${idPrefix}-endpoint`" v-model="form.endpoint" data-mail-cal-endpoint :placeholder="endpointPlaceholderForKind(form.kind)" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
          </div>
          <div v-if="form.kind === 'jmap'" class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-bearer`">Bearer / API token</Label>
            <SecretInput :id="`${idPrefix}-bearer`" v-model="form.bearerToken" data-mail-cal-bearer-token autocomplete="off" placeholder="••••••••" :disabled="busy" />
          </div>
          <div v-else class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-password`">Password / app password</Label>
            <SecretInput :id="`${idPrefix}-password`" v-model="form.password" data-mail-cal-password autocomplete="off" placeholder="••••••••" :disabled="busy" />
          </div>

          <details data-mail-cal-server-details class="group rounded-xl border border-border p-3">
            <summary class="flex cursor-pointer list-none items-center gap-1.5 text-xs font-medium text-muted-foreground select-none pointer-coarse:min-h-11 [&::-webkit-details-marker]:hidden">
              <ChevronRight class="size-3.5 shrink-0 transition-transform group-open:rotate-90" aria-hidden="true" />
              <span>Server &amp; advanced settings</span>
              <span v-if="activePreset.serverSummary" class="ml-auto truncate font-mono text-[0.7rem] text-muted-foreground">{{ activePreset.serverSummary }}</span>
            </summary>
            <div class="mt-3 flex flex-col gap-3">
              <div v-if="form.provider !== 'custom'" class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-endpoint`">{{ endpointLabelForKind(form.kind) }}</Label>
                <Input :id="`${idPrefix}-endpoint`" v-model="form.endpoint" data-mail-cal-endpoint :placeholder="endpointPlaceholderForKind(form.kind)" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
              </div>
              <template v-if="isImap">
                <div class="flex items-center gap-2 text-sm">
                  <Checkbox :id="`${idPrefix}-use-tls`" :model-value="form.useTls" data-mail-cal-use-tls :disabled="busy" @update:model-value="(v) => { form.useTls = v === true }" />
                  <Label :for="`${idPrefix}-use-tls`" class="cursor-pointer font-normal">Use implicit TLS for IMAP (port 993; uncheck for STARTTLS on 143)</Label>
                </div>
                <div class="grid gap-3 sm:grid-cols-2">
                  <div class="flex flex-col gap-1.5">
                    <Label :for="`${idPrefix}-username`">IMAP username (optional)</Label>
                    <Input :id="`${idPrefix}-username`" v-model="form.username" data-mail-cal-username placeholder="Defaults to account address" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
                  </div>
                  <div class="flex flex-col gap-1.5">
                    <Label :for="`${idPrefix}-smtp-endpoint`">SMTP server (optional host:port)</Label>
                    <Input :id="`${idPrefix}-smtp-endpoint`" v-model="form.smtpEndpoint" data-mail-cal-smtp-endpoint placeholder="smtp.example.com:465" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
                  </div>
                </div>
                <div class="flex items-center gap-2 text-sm">
                  <Checkbox :id="`${idPrefix}-smtp-use-tls`" :model-value="form.smtpUseTls" data-mail-cal-smtp-use-tls :disabled="busy" @update:model-value="(v) => { form.smtpUseTls = v === true }" />
                  <Label :for="`${idPrefix}-smtp-use-tls`" class="cursor-pointer font-normal">Implicit TLS for SMTP (465 vs STARTTLS 587)</Label>
                </div>
                <div v-if="form.provider === 'icloud'" class="flex flex-col gap-1.5">
                  <Label :for="`${idPrefix}-icloud-caldav`">CalDAV server (optional)</Label>
                  <Input :id="`${idPrefix}-icloud-caldav`" v-model="form.defaultCalendarId" data-mail-cal-default-calendar placeholder="caldav.icloud.com" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
                </div>
              </template>
              <template v-else-if="isCalDav">
                <div class="grid gap-3 sm:grid-cols-2">
                  <div class="flex flex-col gap-1.5">
                    <Label :for="`${idPrefix}-username`">Username (optional)</Label>
                    <Input :id="`${idPrefix}-username`" v-model="form.username" data-mail-cal-username placeholder="Defaults to account address" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
                  </div>
                  <div class="flex flex-col gap-1.5">
                    <Label :for="`${idPrefix}-calendar-id`">Default calendar path / ID (optional)</Label>
                    <Input :id="`${idPrefix}-calendar-id`" v-model="form.defaultCalendarId" data-mail-cal-default-calendar placeholder="/calendars/alice/default/" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :disabled="busy" />
                  </div>
                </div>
              </template>
            </div>
          </details>
        </template>

        <div v-if="form.kind !== 'caldav'" class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-access-mode`">Mail access mode</Label>
          <Select v-model="form.mailAccessMode" :disabled="busy">
            <SelectTrigger :id="`${idPrefix}-access-mode`" data-mail-cal-access-mode-select class="w-full"><SelectValue /></SelectTrigger>
            <SelectContent>
              <SelectItem value="full">Full (read, draft, and send with approval)</SelectItem>
              <SelectItem value="draft_only">Draft-only (read and create drafts; sending disabled)</SelectItem>
              <SelectItem value="read_only">Read-only (search and read only; drafts &amp; sending disabled)</SelectItem>
            </SelectContent>
          </Select>
        </div>

        <div v-if="mode === 'personal'" class="flex items-start gap-2 rounded-xl border bg-muted/30 px-3 py-2.5 text-sm">
          <Checkbox :id="`${idPrefix}-shared-rooms-approval`" :model-value="form.allowInSharedRoomsWithApproval" data-mail-cal-shared-rooms-approval :disabled="busy" class="mt-0.5" @update:model-value="(v) => { form.allowInSharedRoomsWithApproval = v === true }" />
          <Label :for="`${idPrefix}-shared-rooms-approval`" class="flex cursor-pointer flex-col items-start gap-0.5 font-normal">
            <span class="font-medium">Allow in shared rooms (with my approval)</span>
            <span class="text-xs text-muted-foreground">When enabled, agents can use this account when you ask in a shared room, and every read or write will pause for your approval prompt.</span>
          </Label>
        </div>

        <div v-if="!isGoogle || editing" class="flex flex-wrap gap-2 pt-1">
          <Button v-if="!isGoogle" type="submit" data-mail-cal-save class="pointer-coarse:min-h-11" :disabled="busy">{{ editing ? 'Save changes' : 'Connect account' }}</Button>
          <Button v-if="editing" type="button" variant="outline" data-mail-cal-cancel class="pointer-coarse:min-h-11" :disabled="busy" @click="emit('cancel')">Cancel</Button>
        </div>
      </form>
    </CardContent>
  </Card>
</template>
