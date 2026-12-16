<script setup lang="ts">
import { Pencil } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { getSystemEmail, saveSystemEmail, testSystemEmail, type SystemEmailView } from '../api'

type SecurityMode = 'starttls' | 'implicit-tls' | 'plain'
interface SmtpPreset {
  id: 'resend' | 'postmark' | 'ses' | 'fastmail' | 'custom'
  label: string
  host: string
  port: number
  securityMode: SecurityMode
  defaultUsername?: string
  hint?: string
}

const SMTP_PRESETS: SmtpPreset[] = [
  { id: 'resend', label: 'Resend', host: 'smtp.resend.com', port: 465, securityMode: 'implicit-tls', defaultUsername: 'resend', hint: 'Use "resend" as username and your Resend API key as password.' },
  { id: 'postmark', label: 'Postmark', host: 'smtp.postmarkapp.com', port: 587, securityMode: 'starttls', hint: 'Use your Postmark Server API token as username and password.' },
  { id: 'ses', label: 'Amazon SES', host: 'email-smtp.us-east-1.amazonaws.com', port: 587, securityMode: 'starttls', hint: 'Replace us-east-1 with your SES region if needed, using SMTP credentials.' },
  { id: 'fastmail', label: 'Fastmail', host: 'smtp.fastmail.com', port: 465, securityMode: 'implicit-tls', hint: 'Use your Fastmail address and an app-specific password.' },
  { id: 'custom', label: 'Custom SMTP', host: '', port: 587, securityMode: 'starttls' },
]
const DEFAULT_PORTS: Record<SecurityMode, number> = { starttls: 587, 'implicit-tls': 465, plain: 25 }
const STANDARD_PORTS = new Set<number>([587, 465, 25])

const viewSecurityMode = (v: SystemEmailView): SecurityMode =>
  v.useImplicitTls ? 'implicit-tls' : v.requireStartTls ? 'starttls' : 'plain'
const securityModeLabel = (mode: SecurityMode) =>
  mode === 'implicit-tls' ? 'Implicit TLS' : mode === 'plain' ? 'Plain' : 'STARTTLS'

function detectPreset(h: string): SmtpPreset['id'] {
  const clean = h.trim().toLowerCase()
  if (clean === 'smtp.resend.com') return 'resend'
  if (clean === 'smtp.postmarkapp.com') return 'postmark'
  if (clean.startsWith('email-smtp.') && clean.endsWith('.amazonaws.com')) return 'ses'
  if (clean === 'smtp.fastmail.com') return 'fastmail'
  return 'custom'
}

const idPrefix = useId()
const queryClient = useQueryClient()
const query = useQuery({ queryKey: keys.adminOrg.systemEmail(), queryFn: getSystemEmail })

const enabled = shallowRef(false)
const host = shallowRef('')
const port = shallowRef<number | string>(587)
const securityMode = shallowRef<SecurityMode>('starttls')
const username = shallowRef('')
const password = shallowRef('')
const fromAddress = shallowRef('')
const fromName = shallowRef('')
const selectedPresetId = shallowRef<SmtpPreset['id']>('custom')
const editing = shallowRef(false)
const testToEmail = shallowRef('')
const testResult = shallowRef<{ ok: boolean; error?: string | null } | null>(null)
const saveError = shallowRef<string | null>(null)
const hydrated = shallowRef(false)
let suppressPortSync = false

function applyView(v: SystemEmailView) {
  suppressPortSync = true
  enabled.value = v.enabled
  host.value = v.host
  port.value = v.port || 587
  securityMode.value = viewSecurityMode(v)
  username.value = v.username ?? ''
  password.value = ''
  fromAddress.value = v.fromAddress
  fromName.value = v.fromName ?? ''
  selectedPresetId.value = detectPreset(v.host)
  suppressPortSync = false
}

watch(() => query.data.value, (v) => {
  if (!v || hydrated.value) return
  hydrated.value = true
  applyView(v)
}, { immediate: true })

watch(securityMode, (next) => {
  if (suppressPortSync) return
  if (String(port.value).trim() === '' || STANDARD_PORTS.has(Number(port.value))) {
    port.value = DEFAULT_PORTS[next]
  }
})

function applyPreset(preset: SmtpPreset) {
  selectedPresetId.value = preset.id
  suppressPortSync = true
  if (preset.id === 'custom') {
    const knownHosts = new Set(SMTP_PRESETS.filter((p) => p.id !== 'custom').map((p) => p.host))
    if (knownHosts.has(host.value.trim())) {
      host.value = ''
      port.value = 587
      securityMode.value = 'starttls'
    }
  } else {
    host.value = preset.host
    port.value = preset.port
    securityMode.value = preset.securityMode
    if (preset.defaultUsername && (!username.value.trim() || username.value.trim() === 'resend')) {
      username.value = preset.defaultUsername
    }
  }
  suppressPortSync = false
}

const activePreset = computed(() => SMTP_PRESETS.find((p) => p.id === selectedPresetId.value) ?? null)
const isConfigured = computed(() => Boolean(query.data.value?.host?.trim()))
const passwordSet = computed(() => query.data.value?.passwordSet ?? false)

const isDirty = computed(() => {
  const saved = query.data.value
  if (!saved) return false
  return (
    enabled.value !== saved.enabled
    || host.value.trim() !== saved.host.trim()
    || (Number(port.value) || 587) !== (saved.port || 587)
    || securityMode.value !== viewSecurityMode(saved)
    || username.value.trim() !== (saved.username ?? '').trim()
    || password.value.length > 0
    || fromAddress.value.trim() !== saved.fromAddress.trim()
    || fromName.value.trim() !== (saved.fromName ?? '').trim()
  )
})

const testDisabledReason = computed(() => (!isConfigured.value || isDirty.value ? 'Save settings before sending a test email.' : null))

function openEdit() {
  if (query.data.value) applyView(query.data.value)
  saveError.value = null
  editing.value = true
}

function cancelEdit() {
  if (query.data.value) applyView(query.data.value)
  saveError.value = null
  editing.value = false
}

const saveMutation = useMutation({
  mutationFn: () =>
    saveSystemEmail({
      enabled: enabled.value,
      host: host.value.trim(),
      port: Number(port.value) || 587,
      useImplicitTls: securityMode.value === 'implicit-tls',
      requireStartTls: securityMode.value === 'starttls',
      username: username.value.trim() || null,
      password: password.value || null,
      fromAddress: fromAddress.value.trim(),
      fromName: fromName.value.trim() || null,
    }),
  onMutate: () => { saveError.value = null },
  onSuccess: async (updated) => {
    queryClient.setQueryData(keys.adminOrg.systemEmail(), updated)
    applyView(updated)
    editing.value = false
    toast.success('System email settings saved.')
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.adminOrg.root() }),
      queryClient.invalidateQueries({ queryKey: keys.profile.email() }),
      queryClient.invalidateQueries({ queryKey: keys.profile.emailDigest() }),
    ])
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : 'Could not save system email settings.'
    saveError.value = message
    toast.error(message)
  },
})

const testMutation = useMutation({
  mutationFn: () => testSystemEmail(testToEmail.value.trim() || null),
  onMutate: () => { testResult.value = null },
  onSuccess: (res) => {
    testResult.value = res
    if (res.ok) toast.success('Test email sent.')
    else toast.error(res.error || 'Test email failed.')
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : 'Could not send test email.'
    testResult.value = { ok: false, error: message }
    toast.error(message)
  },
})

const loadError = computed(() =>
  query.error.value ? (query.error.value instanceof ApiError ? query.error.value.message : 'Could not load system email settings.') : null,
)
</script>

<template>
  <div class="flex flex-col gap-6">
    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ loadError }}
    </p>

    <Card>
      <CardHeader>
        <div class="flex flex-wrap items-start justify-between gap-2">
          <div>
            <CardTitle>System email (SMTP)</CardTitle>
            <CardDescription>Configure outbound SMTP for member invites, account recovery, and offline digests.</CardDescription>
          </div>
          <Badge v-if="query.data.value" :variant="query.data.value.enabled ? 'default' : 'secondary'">
            {{ query.data.value.enabled ? 'Enabled' : 'Disabled' }}
          </Badge>
        </div>
      </CardHeader>
      <CardContent>
        <div v-if="query.isPending.value" class="flex flex-col gap-3" aria-busy="true" aria-label="Loading system email settings">
          <Skeleton class="h-10 w-full rounded-xl" />
          <Skeleton class="h-10 w-full rounded-xl" />
          <Skeleton class="h-10 w-40 rounded-xl" />
        </div>

        <div v-else-if="isConfigured && !editing && query.data.value" data-smtp-summary class="flex flex-col gap-3">
          <div class="flex flex-wrap items-center justify-between gap-3 rounded-xl border bg-muted/25 px-4 py-3 text-sm">
            <div class="min-w-0 space-y-1">
              <div class="flex flex-wrap items-center gap-2">
                <span class="font-mono font-semibold text-foreground">{{ query.data.value.host }}:{{ query.data.value.port }}</span>
                <Badge variant="outline">{{ securityModeLabel(viewSecurityMode(query.data.value)) }}</Badge>
                <Badge v-if="passwordSet" variant="outline">Password saved</Badge>
              </div>
              <p class="text-xs text-muted-foreground">
                From:
                <span class="font-medium text-foreground">
                  {{ query.data.value.fromName ? `${query.data.value.fromName} <${query.data.value.fromAddress}>` : query.data.value.fromAddress }}
                </span>
                <span v-if="query.data.value.username"> · User: <code class="font-mono">{{ query.data.value.username }}</code></span>
              </p>
            </div>
            <Button type="button" variant="outline" size="sm" class="shrink-0 pointer-coarse:min-h-11" data-smtp-edit-toggle @click="openEdit">
              <Pencil class="size-3.5" />
              Edit settings
            </Button>
          </div>
        </div>

        <form v-else @submit.prevent="saveMutation.mutate()">
          <FieldGroup>
            <p v-if="saveError" data-save-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
              {{ saveError }}
            </p>

            <div class="flex flex-col gap-2">
              <span class="text-xs font-medium text-muted-foreground">Provider preset</span>
              <div class="flex flex-wrap gap-2">
                <Button
                  v-for="preset in SMTP_PRESETS"
                  :key="preset.id"
                  type="button"
                  size="sm"
                  class="pointer-coarse:min-h-11"
                  :variant="selectedPresetId === preset.id ? 'secondary' : 'outline'"
                  :data-smtp-preset="preset.id"
                  @click="applyPreset(preset)"
                >
                  {{ preset.label }}
                </Button>
              </div>
              <p v-if="activePreset?.hint" class="text-xs text-muted-foreground">{{ activePreset.hint }}</p>
            </div>

            <div class="flex items-center justify-between gap-3 rounded-xl border border-border/60 bg-background/40 px-3 py-2.5">
              <div class="space-y-0.5">
                <Label :for="`${idPrefix}-enabled`" class="text-sm font-medium">Enable system email</Label>
                <p class="text-xs text-muted-foreground">Allow Meshstead to send invite, recovery, and notification emails.</p>
              </div>
              <Checkbox :id="`${idPrefix}-enabled`" v-model="enabled" />
            </div>

            <div class="grid gap-4 sm:grid-cols-[1fr_8rem_12rem]">
              <Field>
                <FieldLabel :for="`${idPrefix}-host`">SMTP host</FieldLabel>
                <Input :id="`${idPrefix}-host`" v-model="host" data-smtp-host autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="smtp.example.com" />
              </Field>
              <Field>
                <FieldLabel :for="`${idPrefix}-port`">Port</FieldLabel>
                <Input :id="`${idPrefix}-port`" v-model="port" data-smtp-port type="number" min="1" max="65535" />
              </Field>
              <Field>
                <FieldLabel :for="`${idPrefix}-security`">Security mode</FieldLabel>
                <Select v-model="securityMode">
                  <SelectTrigger :id="`${idPrefix}-security`" data-smtp-security class="w-full"><SelectValue /></SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem value="starttls">STARTTLS</SelectItem>
                      <SelectItem value="implicit-tls">Implicit TLS</SelectItem>
                      <SelectItem value="plain">Plain</SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
                <FieldDescription v-if="securityMode === 'plain'" class="text-destructive">
                  Plain SMTP does not encrypt traffic; authentication is disabled without STARTTLS or implicit TLS.
                </FieldDescription>
              </Field>
            </div>

            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel :for="`${idPrefix}-username`">Username</FieldLabel>
                <Input :id="`${idPrefix}-username`" v-model="username" data-smtp-username autocomplete="off" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="Optional" />
              </Field>
              <Field>
                <FieldLabel :for="`${idPrefix}-password`">Password</FieldLabel>
                <SecretInput :id="`${idPrefix}-password`" v-model="password" data-smtp-password autocomplete="new-password" :placeholder="passwordSet ? '••••' : ''" />
                <FieldDescription v-if="passwordSet">Leave blank to keep saved password.</FieldDescription>
              </Field>
            </div>

            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel :for="`${idPrefix}-from-address`">From address</FieldLabel>
                <Input :id="`${idPrefix}-from-address`" v-model="fromAddress" data-smtp-from-address type="email" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="noreply@example.com" />
              </Field>
              <Field>
                <FieldLabel :for="`${idPrefix}-from-name`">From name</FieldLabel>
                <Input :id="`${idPrefix}-from-name`" v-model="fromName" data-smtp-from-name placeholder="Meshstead" />
              </Field>
            </div>

            <div class="flex flex-wrap items-center gap-2">
              <Button type="submit" size="lg" class="pointer-coarse:min-h-11" :disabled="saveMutation.isPending.value">
                {{ saveMutation.isPending.value ? 'Saving…' : 'Save settings' }}
              </Button>
              <Button v-if="isConfigured" type="button" variant="outline" size="lg" class="pointer-coarse:min-h-11" :disabled="saveMutation.isPending.value" data-smtp-edit-cancel @click="cancelEdit">
                Cancel
              </Button>
            </div>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle>Send test email</CardTitle>
        <CardDescription>Verify your saved SMTP settings by sending a test message.</CardDescription>
      </CardHeader>
      <CardContent>
        <div class="flex flex-col gap-3">
          <div class="flex flex-col gap-3 sm:flex-row sm:items-end">
            <Field class="flex-1">
              <FieldLabel :for="`${idPrefix}-test-to`">Recipient email (optional)</FieldLabel>
              <Input :id="`${idPrefix}-test-to`" v-model="testToEmail" data-smtp-test-to type="email" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="Defaults to your account email" />
            </Field>
            <Button type="button" variant="outline" size="lg" class="shrink-0 pointer-coarse:min-h-11" data-smtp-test-btn :disabled="testMutation.isPending.value || saveMutation.isPending.value || Boolean(testDisabledReason)" @click="testMutation.mutate()">
              {{ testMutation.isPending.value ? 'Sending…' : 'Send test email' }}
            </Button>
          </div>
          <p v-if="testDisabledReason" data-smtp-test-hint class="text-xs text-muted-foreground">{{ testDisabledReason }}</p>
          <p
            v-if="testResult"
            data-test-result
            :role="testResult.ok ? 'status' : 'alert'"
            :class="testResult.ok
              ? 'rounded-2xl border border-status-success/40 bg-status-success/10 px-4 py-3 text-sm font-semibold text-status-success'
              : 'rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive'"
          >
            {{ testResult.ok ? 'Test email sent successfully.' : (testResult.error || 'Test email failed.') }}
          </p>
        </div>
      </CardContent>
    </Card>
  </div>
</template>
