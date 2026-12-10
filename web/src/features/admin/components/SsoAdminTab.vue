<script setup lang="ts">
import { Check, Copy } from '@lucide/vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { problemMessage } from '@/features/auth/messages'
import {
  deleteAdminOidc,
  getAdminOidc,
  OIDC_PRESETS,
  putAdminOidc,
  testAdminOidc,
  type OidcDiscoveryTestView,
  type OidcProviderPreset,
} from '@/features/auth/oidcApi'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { Spinner } from '@/shared/ui/spinner'

const queryClient = useQueryClient()
const configQuery = useQuery({ queryKey: keys.oidcAdmin.config(), queryFn: getAdminOidc })
const config = computed(() => configQuery.data.value)

const enabled = shallowRef(false)
const ssoOnly = shallowRef(false)
const displayName = shallowRef('Single sign-on')
const issuerUrl = shallowRef('')
const clientId = shallowRef('')
const clientSecret = shallowRef('')
const scopesText = shallowRef('openid profile email')
const domainsText = shallowRef('')
const autoProvisionUsers = shallowRef(false)
const selectedPreset = shallowRef<OidcProviderPreset['id']>('custom')
const issuerHint = shallowRef('https://idp.example.com')

const busy = shallowRef<'save' | 'delete' | 'test' | null>(null)
const error = shallowRef('')
const { copy, copied } = useClipboard({ copiedDuring: 2000, legacy: true })
const testResult = shallowRef<OidcDiscoveryTestView | null>(null)

const confirmKind = shallowRef<'enable-sso-only' | 'disable-oidc' | 'remove-oidc' | null>(null)
const confirmOpen = computed({
  get: () => confirmKind.value !== null,
  set: (v: boolean) => {
    if (!v) confirmKind.value = null
  },
})

const confirmTitle = computed(() => {
  switch (confirmKind.value) {
    case 'enable-sso-only':
      return 'Require single sign-on'
    case 'disable-oidc':
      return 'Disable single sign-on'
    case 'remove-oidc':
      return 'Remove single sign-on configuration'
    default:
      return ''
  }
})

const confirmDescription = computed(() => {
  const unlinked = config.value?.unlinkedActiveMemberCount ?? 0
  const oidcOnly = config.value?.oidcOnlyMemberCount ?? 0
  switch (confirmKind.value) {
    case 'enable-sso-only': {
      const countNote =
        unlinked > 0
          ? `${unlinked} active member${unlinked === 1 ? ' does' : 's do'} not have a linked SSO account and will not be able to sign in until linked. `
          : ''
      return `${countNote}Local password and passkey sign-in will be disabled. If needed later, an admin can issue a break-glass link using the CLI recovery-invite command.`
    }
    case 'disable-oidc': {
      const countNote =
        oidcOnly > 0
          ? `${oidcOnly} member${oidcOnly === 1 ? ' has' : 's have'} no password or passkey and will not be able to sign in. `
          : ''
      return `${countNote}You can issue a break-glass link for affected members using the CLI recovery-invite command.`
    }
    case 'remove-oidc': {
      const countNote =
        oidcOnly > 0
          ? `${oidcOnly} member${oidcOnly === 1 ? ' has' : 's have'} no password or passkey and will lose their only sign-in method. `
          : ''
      return `${countNote}You can issue a break-glass link for affected members using the CLI recovery-invite command.`
    }
    default:
      return ''
  }
})

watch(
  config,
  (val) => {
    if (!val) return
    enabled.value = val.enabled
    ssoOnly.value = Boolean(val.enabled && val.ssoOnly)
    displayName.value = val.providerDisplay || 'Single sign-on'
    issuerUrl.value = val.issuerUrl
    clientId.value = val.clientId
    clientSecret.value = ''
    scopesText.value = val.scopes.join(' ')
    domainsText.value = val.allowedEmailDomains.join(', ')
    autoProvisionUsers.value = val.autoProvisionUsers
  },
  { immediate: true },
)

watch(enabled, (isEnabled) => {
  if (!isEnabled) ssoOnly.value = false
})

function applyPreset(preset: OidcProviderPreset) {
  selectedPreset.value = preset.id
  displayName.value = preset.displayName
  scopesText.value = preset.defaultScopes.join(' ')
  issuerHint.value = preset.issuerHint
}

async function copyCallbackUrl() {
  if (!config.value?.callbackUrl) return
  try {
    await copy(config.value.callbackUrl)
  } catch {
    toast.error('Could not copy callback URL.')
  }
}

function parseList(raw: string): string[] {
  return raw
    .split(/[\s,]+/)
    .map((s) => s.trim())
    .filter(Boolean)
}

function requestSave() {
  if (busy.value) return
  const enablingSsoOnly = !config.value?.ssoOnly && enabled.value && ssoOnly.value
  const disablingOidc = Boolean(config.value?.enabled && !enabled.value)
  if (enablingSsoOnly) {
    confirmKind.value = 'enable-sso-only'
    return
  }
  if (disablingOidc) {
    confirmKind.value = 'disable-oidc'
    return
  }
  void performSave()
}

async function performSave() {
  if (busy.value) return
  busy.value = 'save'
  error.value = ''
  try {
    await putAdminOidc({
      enabled: enabled.value,
      ssoOnly: enabled.value && ssoOnly.value,
      displayName: displayName.value.trim() || 'Single sign-on',
      issuerUrl: issuerUrl.value.trim(),
      clientId: clientId.value.trim(),
      clientSecret: clientSecret.value.trim() || undefined,
      scopes: parseList(scopesText.value),
      allowedEmailDomains: parseList(domainsText.value),
      autoProvisionUsers: autoProvisionUsers.value,
    })
    clientSecret.value = ''
    toast.success('Single sign-on settings saved.')
    await queryClient.invalidateQueries({ queryKey: keys.oidcAdmin.root() })
  } catch (e) {
    error.value = problemMessage(e)
  } finally {
    busy.value = null
  }
}

async function runTest() {
  if (busy.value) return
  busy.value = 'test'
  error.value = ''
  testResult.value = null
  try {
    testResult.value = await testAdminOidc(issuerUrl.value.trim())
  } catch (e) {
    error.value = problemMessage(e)
  } finally {
    busy.value = null
  }
}

function requestRemove() {
  if (busy.value) return
  confirmKind.value = 'remove-oidc'
}

async function performRemove() {
  if (busy.value) return
  busy.value = 'delete'
  error.value = ''
  testResult.value = null
  try {
    await deleteAdminOidc()
    toast.success('Single sign-on configuration removed.')
    await queryClient.invalidateQueries({ queryKey: keys.oidcAdmin.root() })
  } catch (e) {
    error.value = problemMessage(e)
  } finally {
    busy.value = null
  }
}

async function handleConfirm() {
  const kind = confirmKind.value
  confirmKind.value = null
  if (kind === 'remove-oidc') {
    await performRemove()
  } else if (kind === 'enable-sso-only' || kind === 'disable-oidc') {
    await performSave()
  }
}
</script>

<template>
  <div class="flex flex-col gap-5">
    <div v-if="configQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 15}%` }" />
    </div>

    <template v-else-if="config">
      <Card>
        <CardHeader>
          <CardTitle>OpenID Connect (OIDC) single sign-on</CardTitle>
          <CardDescription>
            Allow members to sign in with Entra ID, Google Workspace, Okta, Authentik, Pocket ID, or any standard OIDC provider.
          </CardDescription>
        </CardHeader>
        <CardContent class="flex flex-col gap-5">
          <div class="flex flex-col gap-2">
            <span class="text-sm font-medium">Provider preset</span>
            <div class="flex flex-wrap gap-2">
              <Button
                v-for="preset in OIDC_PRESETS"
                :key="preset.id"
                type="button"
                size="sm"
                :variant="selectedPreset === preset.id ? 'default' : 'outline'"
                :data-preset="preset.id"
                @click="applyPreset(preset)"
              >
                {{ preset.label }}
              </Button>
            </div>
          </div>

          <div class="flex flex-col gap-1.5 rounded-xl border bg-secondary/40 p-3">
            <span class="text-xs font-medium text-muted-foreground">Redirect / Callback URL (register this in your identity provider)</span>
            <div class="flex items-center gap-2">
              <code class="flex-1 truncate text-xs font-mono" data-callback-url>{{ config.callbackUrl }}</code>
              <Button type="button" size="sm" variant="outline" data-copy-callback @click="copyCallbackUrl">
                <Check v-if="copied" class="size-3.5" />
                <Copy v-else class="size-3.5" />
                {{ copied ? 'Copied' : 'Copy' }}
              </Button>
            </div>
          </div>

          <form data-form="oidc-admin" class="flex flex-col gap-4" @submit.prevent="requestSave">
            <label class="flex items-center gap-2.5 text-sm font-medium">
              <input id="oidc-enabled" v-model="enabled" type="checkbox" class="size-4 rounded border-border" />
              Enable single sign-on on the sign-in page
            </label>

            <div class="flex flex-col gap-1">
              <label class="flex items-center gap-2.5 text-sm font-medium">
                <input
                  id="oidc-sso-only"
                  v-model="ssoOnly"
                  type="checkbox"
                  class="size-4 rounded border-border"
                  :disabled="!enabled"
                />
                Require single sign-on (SSO-only)
              </label>
              <p class="pl-6 text-xs text-muted-foreground">
                Disables local password and passkey sign-in for everyone. You must link your own SSO account before enabling this.
              </p>
            </div>

            <FieldGroup>
              <Field>
                <FieldLabel for="oidc-display-name">Button label</FieldLabel>
                <Input id="oidc-display-name" v-model="displayName" maxlength="100" placeholder="Okta" />
              </Field>
              <Field>
                <FieldLabel for="oidc-issuer">Issuer URL</FieldLabel>
                <Input id="oidc-issuer" v-model="issuerUrl" :placeholder="issuerHint" />
                <FieldDescription>Must use https:// (discovery reads /.well-known/openid-configuration).</FieldDescription>
              </Field>
              <Field>
                <FieldLabel for="oidc-client-id">Client ID</FieldLabel>
                <Input id="oidc-client-id" v-model="clientId" autocomplete="off" />
              </Field>
              <Field>
                <FieldLabel for="oidc-client-secret">Client secret</FieldLabel>
                <Input
                  id="oidc-client-secret"
                  v-model="clientSecret"
                  type="password"
                  autocomplete="new-password"
                  :placeholder="config.clientSecretSet ? `Saved (••••${config.clientSecretLast4 ?? ''}) — leave blank to keep` : 'Optional for public PKCE clients'"
                />
              </Field>
              <Field>
                <FieldLabel for="oidc-scopes">Scopes</FieldLabel>
                <Input id="oidc-scopes" v-model="scopesText" placeholder="openid profile email" />
              </Field>
              <Field>
                <FieldLabel for="oidc-domains">Allowed email domains</FieldLabel>
                <Input id="oidc-domains" v-model="domainsText" placeholder="example.com, subsidiary.com (leave blank for any)" />
              </Field>
            </FieldGroup>

            <label class="flex items-center gap-2.5 text-sm">
              <input id="oidc-auto-provision" v-model="autoProvisionUsers" type="checkbox" class="size-4 rounded border-border" />
              Automatically create a member account on first SSO sign-in
            </label>

            <div v-if="testResult" data-test-result class="rounded-xl border bg-secondary/30 px-3.5 py-2.5 text-sm">
              <template v-if="testResult.reachable">
                Discovery reachable ({{ testResult.latencyMs }} ms); {{ testResult.jwkCount }} signing key(s) found.
              </template>
              <template v-else>
                Could not reach OIDC discovery{{ testResult.statusCode ? ` (HTTP ${testResult.statusCode})` : '' }}.
              </template>
            </div>

            <p v-if="error" data-error role="alert" class="text-sm font-semibold text-destructive">{{ error }}</p>

            <div class="flex flex-wrap gap-2">
              <Button type="submit" :disabled="busy !== null">
                <Spinner v-if="busy === 'save'" data-icon="inline-start" />
                Save settings
              </Button>
              <Button type="button" variant="outline" data-test-oidc :disabled="busy !== null || !issuerUrl.trim()" @click="runTest">
                <Spinner v-if="busy === 'test'" data-icon="inline-start" />
                Test discovery
              </Button>
              <Button
                v-if="config.configured"
                type="button"
                variant="ghost"
                class="text-destructive"
                data-delete-oidc
                :disabled="busy !== null"
                @click="requestRemove"
              >
                Remove
              </Button>
            </div>
          </form>
        </CardContent>
      </Card>
    </template>
  </div>

  <ConfirmDialog
    v-model:open="confirmOpen"
    :title="confirmTitle"
    :description="confirmDescription"
    confirm-label="Continue"
    confirming-label="Saving…"
    confirm-test-id="confirm-oidc-action"
    :variant="confirmKind === 'remove-oidc' ? 'destructive' : 'default'"
    :busy="busy !== null"
    @confirm="handleConfirm"
  />
</template>
