<script setup lang="ts">
import { KeyRound, ShieldCheck } from '@lucide/vue'
import { computed, nextTick, shallowRef, useTemplateRef } from 'vue'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { signInWays } from '@/features/auth/messages'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { Spinner } from '@/shared/ui/spinner'
import ActiveSessionsCard from '../components/ActiveSessionsCard.vue'
import PasskeysCard from '../components/PasskeysCard.vue'
import { useSignInSettings } from '../useSignInSettings'

const {
  mineQuery,
  passkeysQuery,
  sessionsQuery,
  info,
  passkeysData,
  sessions,
  oidcInfo,
  loadError,
  ssoErrorBanner,
  dismissSsoErrorBanner,
  showReverifyPanel,
  canReverifyPasskey,
  canReverifyPassword,
  canReverifyOidc,
  reverifyBusy,
  reverifyError,
  reverifyPasswordText,
  requestReverify,
  doReverifyPasskey,
  doReverifyPassword,
  doReverifyOidc,
  currentPassword,
  nextPassword,
  renameTo,
  renamePassword,
  addName,
  addPasswordText,
  passwordBusy,
  passwordErrors,
  submitChangePassword,
  submitRenameSignIn,
  submitAddPassword,
  submitRemovePassword,
  passkeyBusy,
  passkeyError,
  createPasskey,
  updatePasskeyName,
  removePasskey,
  sessionsBusy,
  sessionsError,
  doRevokeSession,
  doSignOutOtherSessions,
  oidcBusy,
  oidcError,
  linkOidc,
  doUnlinkOidc,
} = useSignInSettings()

const isRecentSignIn = computed(() => info.value?.recentSignIn !== false)
const reverifyPanelRef = useTemplateRef<HTMLElement>('reverifyPanel')
const activePasswordPanel = shallowRef<'change' | 'rename' | null>(null)
const removePasswordDialogOpen = shallowRef(false)
const unlinkOidcDialogOpen = shallowRef(false)

function togglePasswordPanel(panel: 'change' | 'rename') {
  activePasswordPanel.value = activePasswordPanel.value === panel ? null : panel
}

async function handleSubmitChangePassword() {
  await submitChangePassword()
  if (!passwordErrors.value.change) activePasswordPanel.value = null
}

async function handleSubmitRename() {
  await submitRenameSignIn()
  if (!passwordErrors.value.rename) activePasswordPanel.value = null
}

async function handleRequireReverify() {
  requestReverify()
  toast.info('Verify your identity above before making this change.')
  await nextTick()
  const el = reverifyPanelRef.value
  el?.scrollIntoView?.({ behavior: 'smooth', block: 'center' })
  const finePointer = typeof window !== 'undefined' && window.matchMedia?.('(pointer: fine)').matches
  const target = finePointer
    ? el?.querySelector<HTMLElement>('button, input')
    : el?.querySelector<HTMLElement>('button')
  target?.focus?.({ preventScroll: true })
}

function promptRemovePassword() {
  if (!isRecentSignIn.value) {
    void handleRequireReverify()
    return
  }
  removePasswordDialogOpen.value = true
}

async function confirmRemovePassword() {
  await submitRemovePassword()
  removePasswordDialogOpen.value = false
}

function promptUnlinkOidc() {
  if (!isRecentSignIn.value) {
    void handleRequireReverify()
    return
  }
  unlinkOidcDialogOpen.value = true
}

async function confirmUnlinkOidc() {
  await doUnlinkOidc()
  unlinkOidcDialogOpen.value = false
}
</script>

<template>
  <AdminPage title="Sign-in" description="Manage passkeys, username, password, and active sessions.">
    <Alert v-if="ssoErrorBanner" variant="destructive" data-sso-error-banner>
      <AlertDescription class="flex flex-wrap items-center justify-between gap-2">
        <span>{{ ssoErrorBanner }}</span>
        <Button type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" @click="dismissSsoErrorBanner">Dismiss</Button>
      </AlertDescription>
    </Alert>

    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>

    <div v-if="mineQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading sign-in settings">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${100 - n * 20}%` }" />
    </div>

    <template v-else-if="info">
      <div class="flex flex-col gap-1 rounded-2xl border bg-card p-4 shadow-soft sm:p-5">
        <p class="text-[0.9375rem]">Sign-in methods: {{ signInWays(info.passkey, info.password, Boolean(oidcInfo?.linked)) }}</p>
        <p v-if="info.name" class="text-sm text-muted-foreground">Username: <span class="font-mono">{{ info.name }}</span></p>
        <p v-if="info.ssoOnly" class="text-xs text-muted-foreground" data-sso-only-note>
          Single sign-on is required by your organization. Local password and passkey sign-in are disabled.
        </p>
      </div>

      <div ref="reverifyPanel">
        <Card v-if="showReverifyPanel" data-reverify-panel :data-passkey-verify="canReverifyPasskey ? '' : undefined">
          <CardHeader>
            <CardTitle>Verify your identity</CardTitle>
            <CardDescription>Confirm it's you before making sensitive sign-in or session changes.</CardDescription>
          </CardHeader>
          <CardContent class="flex flex-col gap-3">
            <div class="flex flex-wrap gap-2">
              <Button v-if="canReverifyPasskey" type="button" variant="outline" data-verify-passkey class="min-h-11 sm:min-h-9" :disabled="reverifyBusy !== null" @click="doReverifyPasskey">
                <Spinner v-if="reverifyBusy === 'passkey'" data-icon="inline-start" />
                <KeyRound v-else data-icon="inline-start" />
                Verify with passkey
              </Button>
              <Button v-if="canReverifyOidc" type="button" variant="outline" data-verify-oidc class="min-h-11 sm:min-h-9" :disabled="reverifyBusy !== null" @click="doReverifyOidc">
                <Spinner v-if="reverifyBusy === 'oidc'" data-icon="inline-start" />
                <ShieldCheck v-else data-icon="inline-start" />
                Verify with {{ oidcInfo?.providerDisplayName || 'Single sign-on' }}
              </Button>
            </div>

            <form v-if="canReverifyPassword" data-form="reverify-password" class="flex flex-col gap-2 sm:flex-row sm:items-end" @submit.prevent="doReverifyPassword">
              <Field class="flex-1">
                <FieldLabel for="reverify-password-input">Current password</FieldLabel>
                <SecretInput id="reverify-password-input" v-model="reverifyPasswordText" autocomplete="current-password" required />
              </Field>
              <Button type="submit" variant="outline" class="min-h-11 sm:min-h-9" :disabled="reverifyBusy !== null">
                <Spinner v-if="reverifyBusy === 'password'" data-icon="inline-start" />
                Verify password
              </Button>
            </form>

            <p v-if="reverifyError" data-reverify-error role="alert" class="text-sm font-semibold text-destructive">{{ reverifyError }}</p>
          </CardContent>
        </Card>
      </div>

      <PasskeysCard
        v-if="passkeysQuery.isSuccess.value && passkeysData"
        :passkeys="passkeysData.passkeys"
        :can-remove-last="passkeysData.canRemoveLast"
        :sso-only="Boolean(info.ssoOnly)"
        :recent-sign-in="isRecentSignIn"
        :busy="passkeyBusy"
        :error="passkeyError"
        :add-passkey-action="createPasskey"
        :rename-passkey-action="updatePasskeyName"
        :delete-passkey-action="removePasskey"
        @require-reverify="handleRequireReverify"
      />

      <Card v-if="info.password && (!info.ssoOnly || info.canRemovePassword)" data-card="password-credentials">
        <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-3">
          <div class="flex flex-col gap-1">
            <div class="flex flex-wrap items-center gap-2">
              <CardTitle>Password &amp; username</CardTitle>
              <Badge variant="outline" class="border-status-success/40 bg-status-success/10 text-status-success">Active</Badge>
            </div>
            <CardDescription>
              <template v-if="info.name">
                Signed in locally as <span class="font-mono text-foreground">{{ info.name }}</span>.
              </template>
              <template v-else>
                Password sign-in is enabled on your account.
              </template>
            </CardDescription>
          </div>
          <div class="flex flex-wrap gap-2">
            <template v-if="!info.ssoOnly">
              <Button
                type="button"
                variant="outline"
                size="sm"
                class="min-h-11 sm:min-h-9"
                data-open-change-password
                :disabled="passwordBusy !== null"
                @click="togglePasswordPanel('change')"
              >
                {{ activePasswordPanel === 'change' ? 'Close' : 'Change password' }}
              </Button>
              <Button
                type="button"
                variant="outline"
                size="sm"
                class="min-h-11 sm:min-h-9"
                data-open-rename
                :disabled="passwordBusy !== null"
                @click="togglePasswordPanel('rename')"
              >
                {{ activePasswordPanel === 'rename' ? 'Close' : 'Change username' }}
              </Button>
            </template>
            <Button
              v-if="info.canRemovePassword"
              type="button"
              variant="outline"
              size="sm"
              class="min-h-11 text-destructive hover:bg-destructive/10 sm:min-h-9"
              data-remove-password
              :disabled="passwordBusy !== null"
              @click="promptRemovePassword"
            >
              Remove password
            </Button>
          </div>
        </CardHeader>

        <CardContent v-if="activePasswordPanel || passwordErrors.removePassword" class="flex flex-col gap-4">
          <form
            v-if="activePasswordPanel === 'change' && !info.ssoOnly"
            data-form="change"
            class="flex flex-col gap-4 rounded-xl border border-border bg-secondary/30 p-3.5"
            @submit.prevent="handleSubmitChangePassword"
          >
            <!-- So a browser saves the new password under this sign-in name, not another saved one. -->
            <input type="text" autocomplete="username" :value="info.name" hidden readonly />
            <FieldGroup>
              <Field>
                <FieldLabel for="current-password">Current password</FieldLabel>
                <SecretInput id="current-password" v-model="currentPassword" autocomplete="current-password" required />
              </Field>
              <Field>
                <FieldLabel for="new-password">New password</FieldLabel>
                <SecretInput id="new-password" v-model="nextPassword" autocomplete="new-password" maxlength="128" required />
                <FieldDescription>At least 10 characters.</FieldDescription>
              </Field>
            </FieldGroup>
            <p v-if="passwordErrors.change" data-error role="alert" class="text-sm font-semibold text-destructive">{{ passwordErrors.change }}</p>
            <div class="flex flex-wrap gap-2">
              <Button type="submit" size="sm" class="min-h-11 sm:min-h-9" :disabled="passwordBusy !== null">Change password</Button>
              <Button type="button" variant="ghost" size="sm" class="min-h-11 sm:min-h-9" :disabled="passwordBusy !== null" @click="activePasswordPanel = null">Cancel</Button>
            </div>
          </form>

          <form
            v-if="activePasswordPanel === 'rename' && !info.ssoOnly"
            data-form="rename"
            class="flex flex-col gap-4 rounded-xl border border-border bg-secondary/30 p-3.5"
            @submit.prevent="handleSubmitRename"
          >
            <FieldGroup>
              <Field>
                <FieldLabel for="rename-name">New username</FieldLabel>
                <Input id="rename-name" v-model="renameTo" autocomplete="username" autocorrect="off" autocapitalize="none" spellcheck="false" maxlength="32" required />
              </Field>
              <Field>
                <FieldLabel for="rename-password">Current password</FieldLabel>
                <SecretInput id="rename-password" v-model="renamePassword" autocomplete="current-password" required />
              </Field>
            </FieldGroup>
            <p v-if="passwordErrors.rename" data-error role="alert" class="text-sm font-semibold text-destructive">{{ passwordErrors.rename }}</p>
            <div class="flex flex-wrap gap-2">
              <Button type="submit" size="sm" class="min-h-11 sm:min-h-9" :disabled="passwordBusy !== null">Change username</Button>
              <Button type="button" variant="ghost" size="sm" class="min-h-11 sm:min-h-9" :disabled="passwordBusy !== null" @click="activePasswordPanel = null">Cancel</Button>
            </div>
          </form>

          <p v-if="passwordErrors.removePassword" data-error role="alert" class="text-sm font-semibold text-destructive">
            {{ passwordErrors.removePassword }}
          </p>
        </CardContent>
      </Card>

      <Card v-else-if="!info.password && !info.ssoOnly">
        <CardHeader><CardTitle>Add username and password</CardTitle></CardHeader>
        <CardContent>
          <form data-form="add" class="flex flex-col gap-4" @submit.prevent="submitAddPassword">
            <FieldGroup>
              <Field>
                <FieldLabel for="add-name">Username</FieldLabel>
                <Input id="add-name" v-model="addName" autocomplete="username" autocorrect="off" autocapitalize="none" spellcheck="false" maxlength="32" required />
              </Field>
              <Field>
                <FieldLabel for="add-password">Password</FieldLabel>
                <SecretInput id="add-password" v-model="addPasswordText" autocomplete="new-password" maxlength="128" required />
                <FieldDescription>At least 10 characters.</FieldDescription>
              </Field>
            </FieldGroup>
            <p v-if="passwordErrors.add" data-error role="alert" class="text-sm font-semibold text-destructive">{{ passwordErrors.add }}</p>
            <Button type="submit" class="self-start min-h-11 sm:min-h-9" :disabled="passwordBusy !== null || reverifyBusy !== null">Add a password</Button>
          </form>
        </CardContent>
      </Card>

      <Card v-if="oidcInfo && (oidcInfo.providerEnabled || oidcInfo.linked)" data-card="oidc">
        <CardHeader><CardTitle>{{ oidcInfo.providerDisplayName || 'Single sign-on' }}</CardTitle></CardHeader>
        <CardContent class="flex flex-col gap-3">
          <template v-if="oidcInfo.linked">
            <p class="text-sm text-muted-foreground">
              Linked account:
              <span class="font-medium text-foreground">{{ oidcInfo.email || oidcInfo.displayName || 'Connected' }}</span>
            </p>
            <p v-if="!oidcInfo.canUnlink" class="text-xs text-muted-foreground">
              Add a password or passkey before unlinking single sign-on.
            </p>
            <p v-if="oidcError" data-error role="alert" class="text-sm font-semibold text-destructive">{{ oidcError }}</p>
            <Button type="button" variant="outline" class="self-start min-h-11 text-destructive hover:bg-destructive/10 sm:min-h-9" data-oidc-unlink :disabled="!oidcInfo.canUnlink || oidcBusy" @click="promptUnlinkOidc">
              Unlink single sign-on
            </Button>
          </template>
          <template v-else>
            <p class="text-sm text-muted-foreground">
              Link your {{ oidcInfo.providerDisplayName || 'SSO' }} account so you can sign in with it.
            </p>
            <p v-if="oidcError" data-error role="alert" class="text-sm font-semibold text-destructive">{{ oidcError }}</p>
            <Button type="button" variant="outline" class="self-start min-h-11 sm:min-h-9" data-oidc-link :disabled="oidcBusy" @click="linkOidc">
              Link {{ oidcInfo.providerDisplayName || 'Single sign-on' }}
            </Button>
          </template>
        </CardContent>
      </Card>

      <ActiveSessionsCard
        v-if="sessionsQuery.isSuccess.value"
        :sessions="sessions"
        :recent-sign-in="isRecentSignIn"
        :busy="sessionsBusy"
        :error="sessionsError"
        :revoke-session-action="doRevokeSession"
        :sign-out-others-action="doSignOutOtherSessions"
        @require-reverify="handleRequireReverify"
      />
    </template>
  </AdminPage>

  <ConfirmDialog
    v-model:open="removePasswordDialogOpen"
    title="Remove password"
    description="Remove your password and username? You will be signed out everywhere else."
    confirm-label="Remove password"
    confirming-label="Removing…"
    confirm-test-id="confirm-remove-password"
    :busy="passwordBusy === 'removePassword'"
    @confirm="confirmRemovePassword"
  />

  <ConfirmDialog
    v-model:open="unlinkOidcDialogOpen"
    title="Unlink single sign-on"
    description="Unlink your single sign-on account? You will need another sign-in method to access your account."
    confirm-label="Unlink"
    confirming-label="Unlinking…"
    confirm-test-id="confirm-unlink-oidc"
    :busy="oidcBusy"
    @confirm="confirmUnlinkOidc"
  />
</template>
