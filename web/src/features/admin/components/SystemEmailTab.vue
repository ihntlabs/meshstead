<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, watch } from 'vue'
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

const testToEmail = shallowRef('')
const testResult = shallowRef<{ ok: boolean; error?: string | null } | null>(null)
const saveError = shallowRef<string | null>(null)
const hydrated = shallowRef(false)

function applyView(v: SystemEmailView) {
  enabled.value = v.enabled
  host.value = v.host
  port.value = v.port || 587
  securityMode.value = v.useImplicitTls ? 'implicit-tls' : v.requireStartTls ? 'starttls' : 'plain'
  username.value = v.username ?? ''
  password.value = ''
  fromAddress.value = v.fromAddress
  fromName.value = v.fromName ?? ''
}

watch(
  () => query.data.value,
  (v) => {
    if (!v || hydrated.value) return
    hydrated.value = true
    applyView(v)
  },
  { immediate: true },
)

const passwordSet = computed(() => query.data.value?.passwordSet ?? false)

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
  onMutate: () => {
    saveError.value = null
  },
  onSuccess: async (updated) => {
    applyView(updated)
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
  onMutate: () => {
    testResult.value = null
  },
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
        <form v-else @submit.prevent="saveMutation.mutate()">
          <FieldGroup>
            <p v-if="saveError" data-save-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
              {{ saveError }}
            </p>

            <div class="flex items-center justify-between gap-3 rounded-xl border border-border/60 bg-background/40 px-3 py-2.5">
              <div class="space-y-0.5">
                <Label for="system-email-enabled" class="text-sm font-medium">Enable system email</Label>
                <p class="text-xs text-muted-foreground">Allow Meshstead to send invite, recovery, and notification emails.</p>
              </div>
              <Checkbox id="system-email-enabled" v-model="enabled" />
            </div>

            <div class="grid gap-4 sm:grid-cols-[1fr_8rem_12rem]">
              <Field>
                <FieldLabel for="system-email-host">SMTP host</FieldLabel>
                <Input
                  id="system-email-host"
                  v-model="host"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="smtp.example.com"
                />
              </Field>
              <Field>
                <FieldLabel for="system-email-port">Port</FieldLabel>
                <Input id="system-email-port" v-model="port" type="number" min="1" max="65535" />
              </Field>
              <Field>
                <FieldLabel for="system-email-security">Security mode</FieldLabel>
                <Select v-model="securityMode">
                  <SelectTrigger id="system-email-security" class="w-full">
                    <SelectValue />
                  </SelectTrigger>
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
                <FieldLabel for="system-email-username">Username</FieldLabel>
                <Input
                  id="system-email-username"
                  v-model="username"
                  autocomplete="off"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="Optional"
                />
              </Field>
              <Field>
                <FieldLabel for="system-email-password">Password</FieldLabel>
                <SecretInput
                  id="system-email-password"
                  v-model="password"
                  autocomplete="new-password"
                  :placeholder="passwordSet ? '••••' : ''"
                />
                <FieldDescription v-if="passwordSet">Leave blank to keep saved password.</FieldDescription>
              </Field>
            </div>

            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="system-email-from-address">From address</FieldLabel>
                <Input
                  id="system-email-from-address"
                  v-model="fromAddress"
                  type="email"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="noreply@example.com"
                />
              </Field>
              <Field>
                <FieldLabel for="system-email-from-name">From name</FieldLabel>
                <Input id="system-email-from-name" v-model="fromName" placeholder="Meshstead" />
              </Field>
            </div>

            <Button type="submit" size="lg" class="self-start" :disabled="saveMutation.isPending.value">
              {{ saveMutation.isPending.value ? 'Saving…' : 'Save settings' }}
            </Button>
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
              <FieldLabel for="system-email-test-to">Recipient email (optional)</FieldLabel>
              <Input
                id="system-email-test-to"
                v-model="testToEmail"
                type="email"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="Defaults to your account email"
              />
            </Field>
            <Button
              type="button"
              variant="outline"
              size="lg"
              class="shrink-0"
              :disabled="testMutation.isPending.value || saveMutation.isPending.value"
              @click="testMutation.mutate()"
            >
              {{ testMutation.isPending.value ? 'Sending…' : 'Send test email' }}
            </Button>
          </div>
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
