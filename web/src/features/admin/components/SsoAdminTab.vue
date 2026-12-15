<script setup lang="ts">
import { Check, ChevronRight, Copy, Eye, EyeOff } from '@lucide/vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { problemMessage } from '@/features/auth/messages'
import {
  deleteAdminOidc,
  getAdminOidc,
  putAdminOidc,
  testAdminOidc,
  type OidcAdminView,
  type OidcDiscoveryTestView,
} from '@/features/auth/oidcApi'
import { keys } from '@/shared/query/keys'
import { Badge, type BadgeVariants } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardAction, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Separator } from '@/shared/ui/separator'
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
const showSecret = shallowRef(false)
const scopesText = shallowRef('openid profile email')
const domainsText = shallowRef('')
const autoProvisionUsers = shallowRef(false)
const advancedOpen = shallowRef(false)

const busy = shallowRef<'save' | 'delete' | 'test' | null>(null)
const error = shallowRef('')
const { copy, copied } = useClipboard({ copiedDuring: 2000, legacy: true })
const testResult = shallowRef<OidcDiscoveryTestView | null>(null)

const statusBadge = computed<{ label: string; variant: BadgeVariants['variant'] }>(() => {
  const val = config.value
  if (val?.enabled && val.ssoOnly) return { label: 'SSO-only', variant: 'default' }
  if (val?.enabled) return { label: 'Enabled', variant: 'secondary' }
  if (val?.configured) return { label: 'Disabled', variant: 'outline' }
  return { label: 'Not configured', variant: 'outline' }
})

const secretPlaceholder = computed(() =>
  config.value?.clientSecretSet
    ? `Saved (••••${config.value.clientSecretLast4 ?? ''}) — leave blank to keep`
    : 'Optional for public PKCE clients',
)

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

function isDefaultScopes(scopes: string[]): boolean {
  const normalized = scopes.map((s) => s.trim().toLowerCase()).filter(Boolean)
  return (
    normalized.length === 3 &&
    normalized[0] === 'openid' &&
    normalized[1] === 'profile' &&
    normalized[2] === 'email'
  )
}

function hasCustomAdvanced(val: OidcAdminView): boolean {
  const display = val.providerDisplay.trim()
  const customDisplay = display !== '' && display !== 'Single sign-on'
  const customScopes = val.scopes.length > 0 && !isDefaultScopes(val.scopes)
  return customDisplay || customScopes || val.allowedEmailDomains.length > 0 || val.autoProvisionUsers
}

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
    showSecret.value = false
    scopesText.value = val.scopes.join(' ')
    domainsText.value = val.allowedEmailDomains.join(', ')
    autoProvisionUsers.value = val.autoProvisionUsers
    advancedOpen.value = hasCustomAdvanced(val)
  },
  { immediate: true },
)

watch(enabled, (isEnabled) => {
  if (!isEnabled) ssoOnly.value = false
})

function onAdvancedToggle(event: Event) {
  advancedOpen.value = (event.target as HTMLDetailsElement).open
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
    showSecret.value = false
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
        <CardHeader class="gap-x-3">
          <CardTitle>OpenID Connect (OIDC) single sign-on</CardTitle>
          <CardDescription>
            Connect Entra ID, Google Workspace, Okta, Authentik, Pocket ID, or any standard OIDC provider.
          </CardDescription>
          <CardAction>
            <Badge :variant="statusBadge.variant" data-sso-status>
              {{ statusBadge.label }}
            </Badge>
          </CardAction>
        </CardHeader>
        <CardContent>
          <form data-form="oidc-admin" class="flex flex-col gap-5" @submit.prevent="requestSave">
            <FieldGroup data-connection-fields>
              <Field>
                <FieldLabel for="oidc-callback-url">Callback URL</FieldLabel>
                <div class="flex items-center gap-2">
                  <Input
                    id="oidc-callback-url"
                    :model-value="config.callbackUrl"
                    readonly
                    data-callback-url
                    class="flex-1 bg-muted/40 font-mono text-sm"
                  />
                  <Button
                    type="button"
                    variant="outline"
                    class="h-11 shrink-0"
                    data-copy-callback
                    @click="copyCallbackUrl"
                  >
                    <Check v-if="copied" class="size-3.5" aria-hidden="true" />
                    <Copy v-else class="size-3.5" aria-hidden="true" />
                    {{ copied ? 'Copied' : 'Copy' }}
                  </Button>
                </div>
                <FieldDescription>Register this redirect URL in your identity provider.</FieldDescription>
              </Field>

              <Field>
                <FieldLabel for="oidc-issuer">Issuer URL</FieldLabel>
                <Input
                  id="oidc-issuer"
                  v-model="issuerUrl"
                  type="url"
                  autocomplete="off"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="https://idp.example.com"
                />
                <FieldDescription>Uses /.well-known/openid-configuration over https://.</FieldDescription>
              </Field>

              <Field>
                <FieldLabel for="oidc-client-id">Client ID</FieldLabel>
                <Input
                  id="oidc-client-id"
                  v-model="clientId"
                  autocomplete="off"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                />
              </Field>

              <Field>
                <FieldLabel for="oidc-client-secret">Client secret</FieldLabel>
                <div class="relative">
                  <Input
                    id="oidc-client-secret"
                    v-model="clientSecret"
                    :type="showSecret ? 'text' : 'password'"
                    autocomplete="new-password"
                    class="pr-11 pointer-coarse:pr-12"
                    :placeholder="secretPlaceholder"
                  />
                  <Button
                    type="button"
                    variant="ghost"
                    size="icon-sm"
                    class="absolute top-1/2 right-1.5 -translate-y-1/2 text-muted-foreground hover:text-foreground pointer-coarse:right-0"
                    :aria-pressed="showSecret"
                    :aria-label="showSecret ? 'Hide client secret' : 'Show client secret'"
                    @click="showSecret = !showSecret"
                  >
                    <EyeOff v-if="showSecret" class="size-4" aria-hidden="true" />
                    <Eye v-else class="size-4" aria-hidden="true" />
                  </Button>
                </div>
              </Field>
            </FieldGroup>

            <Separator />

            <fieldset data-signin-controls>
              <legend class="mb-3 text-sm font-semibold">Sign-in</legend>
              <div class="flex flex-col gap-3">
                <div class="flex items-center gap-3">
                  <Checkbox id="oidc-enabled" v-model="enabled" />
                  <label for="oidc-enabled" class="cursor-pointer text-sm font-medium leading-snug select-none">
                    Enable single sign-on on the sign-in page
                  </label>
                </div>

                <div class="flex items-start gap-3">
                  <Checkbox id="oidc-sso-only" v-model="ssoOnly" :disabled="!enabled" class="mt-0.5" />
                  <div class="flex flex-col gap-1">
                    <label
                      for="oidc-sso-only"
                      class="text-sm font-medium leading-snug select-none"
                      :class="enabled ? 'cursor-pointer' : 'cursor-not-allowed text-muted-foreground'"
                    >
                      Require single sign-on (SSO-only)
                    </label>
                    <p class="text-xs text-muted-foreground">
                      Disables local password and passkey sign-in. Link your own SSO account before enabling.
                    </p>
                  </div>
                </div>
              </div>
            </fieldset>

            <details
              :open="advancedOpen"
              data-advanced-options
              class="group rounded-xl border border-border/70 bg-muted/20"
              @toggle="onAdvancedToggle"
            >
              <summary
                class="flex cursor-pointer list-none items-center gap-2 rounded-xl px-4 py-3 text-sm font-medium select-none focus-visible:outline-none focus-visible:ring-3 focus-visible:ring-ring/50 [&::-webkit-details-marker]:hidden"
              >
                <ChevronRight
                  class="size-4 shrink-0 text-muted-foreground transition-transform duration-150 group-open:rotate-90"
                  aria-hidden="true"
                />
                <span>Advanced options</span>
                <span class="ml-auto hidden text-xs font-normal text-muted-foreground sm:inline group-open:hidden">
                  Button label, scopes, domains
                </span>
              </summary>
              <div class="border-t border-border/60 px-4 py-4">
                <FieldGroup>
                  <Field>
                    <FieldLabel for="oidc-display-name">Button label</FieldLabel>
                    <Input id="oidc-display-name" v-model="displayName" maxlength="100" placeholder="Single sign-on" />
                  </Field>
                  <Field>
                    <FieldLabel for="oidc-scopes">Scopes</FieldLabel>
                    <Input
                      id="oidc-scopes"
                      v-model="scopesText"
                      autocorrect="off"
                      autocapitalize="none"
                      spellcheck="false"
                      placeholder="openid profile email"
                    />
                  </Field>
                  <Field>
                    <FieldLabel for="oidc-domains">Allowed email domains</FieldLabel>
                    <Input
                      id="oidc-domains"
                      v-model="domainsText"
                      autocorrect="off"
                      autocapitalize="none"
                      spellcheck="false"
                      placeholder="example.com, subsidiary.com"
                    />
                  </Field>
                  <div class="flex items-center gap-3">
                    <Checkbox id="oidc-auto-provision" v-model="autoProvisionUsers" />
                    <label for="oidc-auto-provision" class="cursor-pointer text-sm leading-snug select-none">
                      Automatically create a member account on first SSO sign-in
                    </label>
                  </div>
                </FieldGroup>
              </div>
            </details>

            <div v-if="testResult" data-test-result role="status" class="rounded-xl border bg-secondary/30 px-3.5 py-2.5 text-sm">
              <template v-if="testResult.reachable">
                Discovery reachable ({{ testResult.latencyMs }} ms); {{ testResult.jwkCount }} signing key(s) found.
              </template>
              <template v-else>
                Could not reach OIDC discovery{{ testResult.statusCode ? ` (HTTP ${testResult.statusCode})` : '' }}.
              </template>
            </div>

            <p v-if="error" data-error role="alert" class="text-sm font-semibold text-destructive">{{ error }}</p>

            <div class="flex flex-wrap items-center gap-2">
              <Button type="submit" :disabled="busy !== null">
                <Spinner v-if="busy === 'save'" data-icon="inline-start" />
                Save settings
              </Button>
              <Button type="button" variant="outline" data-test-oidc :disabled="busy !== null || !issuerUrl.trim()" @click="runTest">
                <Spinner v-if="busy === 'test'" data-icon="inline-start" />
                Test discovery
              </Button>
              <Button
                v-if="config?.configured"
                type="button"
                variant="ghost"
                class="ml-auto text-destructive"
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
