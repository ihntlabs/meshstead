<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { KeyRound, ShieldCheck } from '@lucide/vue'
import { computed, ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { getMyOidcStatus, startOidcReverify } from '@/features/auth/oidcApi'
import { passkeyErrorMessage, problemMessage } from '@/features/auth/messages'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Field, FieldError, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Spinner } from '@/shared/ui/spinner'
import { cancelPendingMyEmail, getMyEmail, resendMyEmailVerification, updateMyEmail } from '../profileApi'
import { getMySignIn, reverifyPasskey, reverifyPassword } from '../signInApi'

const queryClient = useQueryClient()

const emailQuery = useQuery({
  queryKey: keys.profile.email(),
  queryFn: getMyEmail,
})

const emailInput = ref('')
const emailRefusal = ref<string | null>(null)
const confirmRemoveOpen = shallowRef(false)
const pendingEmailTarget = shallowRef<string | null>(null)

let emailInitialized = false
watch(
  () => emailQuery.data.value,
  (e) => {
    if (!e || emailInitialized) return
    emailInitialized = true
    emailInput.value = e.email ?? ''
  },
  { immediate: true },
)

const currentEmail = computed(() => emailQuery.data.value?.email ?? null)
const canSaveEmail = computed(() => {
  const trimmed = emailInput.value.trim()
  return Boolean(trimmed) && trimmed !== (currentEmail.value ?? '') && !saveEmail.isPending.value
})
const isRemovingPending = computed(() => pendingEmailTarget.value === null)

const reverifyOpen = shallowRef(false)
const reverifyBusy = shallowRef<'passkey' | 'password' | 'oidc' | null>(null)
const reverifyError = shallowRef('')
const reverifyPasswordText = shallowRef('')
const reverifyTotpCode = shallowRef('')

watch(reverifyOpen, (open) => {
  if (!open) {
    reverifyPasswordText.value = ''
    reverifyTotpCode.value = ''
    reverifyError.value = ''
  }
})

const signInQuery = useQuery({
  queryKey: keys.signIn.mine(),
  queryFn: getMySignIn,
  enabled: reverifyOpen,
})

const oidcQuery = useQuery({
  queryKey: keys.signIn.oidc(),
  queryFn: getMyOidcStatus,
  enabled: reverifyOpen,
})

const canReverifyPasskey = computed(() => Boolean(signInQuery.data.value?.passkey && !signInQuery.data.value?.ssoOnly))
const canReverifyPassword = computed(() => Boolean(signInQuery.data.value?.password && !signInQuery.data.value?.ssoOnly))
const canReverifyOidc = computed(() => Boolean(oidcQuery.data.value?.linked && oidcQuery.data.value?.providerEnabled))

const saveEmail = useMutation({
  mutationFn: (target: string | null) => updateMyEmail(target),
  onMutate: () => {
    emailRefusal.value = null
  },
  onSuccess: async (saved, target) => {
    confirmRemoveOpen.value = false
    emailInput.value = saved.email ?? ''
    queryClient.setQueryData(keys.profile.email(), saved)
    if (target === null && !saved.email) {
      toast.success('Email removed.')
    } else if (saved.pendingEmail) {
      toast.success(`Verification email sent to ${saved.pendingEmail}.`)
    } else if (saved.email && !saved.emailVerified && saved.systemEmailConfigured) {
      toast.success(`Verification email sent to ${saved.email}.`)
    } else {
      toast.success('Email saved.')
    }
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.profile.emailDigest() }),
      queryClient.invalidateQueries({ queryKey: keys.people.root() }),
    ])
  },
  onError: (e) => {
    confirmRemoveOpen.value = false
    if (e instanceof ApiError && (e.status === 401 || e.status === 403)) {
      reverifyError.value = ''
      reverifyPasswordText.value = ''
      reverifyTotpCode.value = ''
      reverifyOpen.value = true
    } else if (e instanceof ApiError && (e.status === 400 || e.status === 409)) {
      emailRefusal.value = e.message
    } else {
      toast.error(e instanceof Error ? e.message : 'Could not update email.')
    }
  },
})

function submitEmail() {
  const next = emailInput.value.trim()
  if (!next || next === (currentEmail.value ?? '') || saveEmail.isPending.value) return
  pendingEmailTarget.value = next
  saveEmail.mutate(next)
}

function confirmRemoveEmail() {
  if (saveEmail.isPending.value) return
  pendingEmailTarget.value = null
  saveEmail.mutate(null)
}

async function completeReverify() {
  reverifyOpen.value = false
  reverifyPasswordText.value = ''
  reverifyTotpCode.value = ''
  reverifyError.value = ''
  await queryClient.invalidateQueries({ queryKey: keys.signIn.mine() })
  saveEmail.mutate(pendingEmailTarget.value)
}

async function doReverifyPasskey() {
  if (reverifyBusy.value) return
  reverifyBusy.value = 'passkey'
  reverifyError.value = ''
  try {
    await reverifyPasskey()
    await completeReverify()
  } catch (e) {
    reverifyError.value = passkeyErrorMessage(e, 'use')
  } finally {
    reverifyBusy.value = null
  }
}

async function doReverifyPassword() {
  if (reverifyBusy.value) return
  reverifyBusy.value = 'password'
  reverifyError.value = ''
  try {
    await reverifyPassword(reverifyPasswordText.value, reverifyTotpCode.value.trim() || undefined)
    await completeReverify()
  } catch (e) {
    reverifyError.value = problemMessage(e)
  } finally {
    reverifyPasswordText.value = ''
    reverifyTotpCode.value = ''
    reverifyBusy.value = null
  }
}

async function doReverifyOidc() {
  if (reverifyBusy.value) return
  reverifyBusy.value = 'oidc'
  reverifyError.value = ''
  try {
    const { authorizeUrl } = await startOidcReverify('/settings/account?tab=profile')
    window.location.assign(authorizeUrl)
  } catch (e) {
    reverifyError.value = problemMessage(e)
    reverifyBusy.value = null
  }
}

const resendVerification = useMutation({
  mutationFn: resendMyEmailVerification,
  onSuccess: () => {
    toast.success('Verification email sent.')
  },
  onError: (e) => {
    toast.error(e instanceof Error ? e.message : 'Could not send verification email.')
  },
})

const cancelPendingEmail = useMutation({
  mutationFn: cancelPendingMyEmail,
  onSuccess: (saved) => {
    queryClient.setQueryData(keys.profile.email(), saved)
    emailInput.value = saved.email ?? ''
    toast.success('Pending email change cancelled.')
  },
  onError: (e) => {
    toast.error(e instanceof Error ? e.message : 'Could not cancel pending email.')
  },
})
</script>

<template>
  <Card data-email-card>
    <CardHeader>
      <div class="flex flex-wrap items-center justify-between gap-2">
        <CardTitle>Email</CardTitle>
        <Badge
          v-if="currentEmail && emailQuery.data.value?.emailVerified"
          variant="outline"
          data-email-verified-badge
          class="border-status-success/40 bg-status-success/10 text-status-success"
        >
          Verified
        </Badge>
        <Badge
          v-else-if="currentEmail && !emailQuery.data.value?.emailVerified"
          variant="outline"
          data-email-unverified-badge
          class="border-status-warning/40 bg-status-warning/10 text-status-warning"
        >
          Unverified
        </Badge>
      </div>
      <CardDescription>
        Used for sign-in (once verified), account recovery, security alerts, and optional offline digests.
      </CardDescription>
    </CardHeader>
    <CardContent class="flex flex-col gap-4">
      <p
        v-if="emailQuery.data.value && !emailQuery.data.value.systemEmailConfigured"
        data-smtp-unconfigured-note
        class="rounded-xl border bg-muted/40 px-3.5 py-2.5 text-sm text-muted-foreground"
      >
        System email (SMTP) is not configured by an administrator yet. You can still save your email address for when it is enabled.
      </p>

      <div
        v-if="emailQuery.data.value?.pendingEmail"
        data-pending-email-banner
        class="flex flex-col gap-3 rounded-xl border border-status-warning/30 bg-status-warning/10 px-3.5 py-3 text-sm"
      >
        <p class="text-foreground">
          Verification sent to <span class="font-mono font-medium">{{ emailQuery.data.value.pendingEmail }}</span>. Click the link in that email to confirm.
        </p>
        <div class="flex flex-wrap gap-2">
          <Button type="button" variant="outline" size="sm" class="min-h-10 sm:min-h-8" data-resend-verification :disabled="resendVerification.isPending.value" @click="resendVerification.mutate()">
            <Spinner v-if="resendVerification.isPending.value" data-icon="inline-start" />
            Resend verification
          </Button>
          <Button type="button" variant="ghost" size="sm" class="min-h-10 sm:min-h-8" data-cancel-pending-email :disabled="cancelPendingEmail.isPending.value" @click="cancelPendingEmail.mutate()">
            Cancel
          </Button>
        </div>
      </div>

      <div
        v-else-if="currentEmail && !emailQuery.data.value?.emailVerified && emailQuery.data.value?.systemEmailConfigured"
        class="flex flex-wrap items-center justify-between gap-3 rounded-xl border border-status-warning/30 bg-status-warning/10 px-3.5 py-3 text-sm"
      >
        <p class="text-foreground">Verify this email address to enable signing in with it.</p>
        <Button type="button" variant="outline" size="sm" class="min-h-10 sm:min-h-8" data-send-verification-email :disabled="resendVerification.isPending.value" @click="resendVerification.mutate()">
          <Spinner v-if="resendVerification.isPending.value" data-icon="inline-start" />
          Send verification email
        </Button>
      </div>

      <form data-email-form novalidate @submit.prevent="submitEmail">
        <FieldGroup>
          <Field>
            <FieldLabel for="profile-email">Email address</FieldLabel>
            <Input
              id="profile-email"
              v-model="emailInput"
              type="email"
              autocomplete="email"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              maxlength="254"
              placeholder="you@example.com"
              @input="emailRefusal = null"
            />
          </Field>

          <FieldError v-if="emailRefusal" data-email-error role="alert">{{ emailRefusal }}</FieldError>

          <div class="flex flex-wrap items-center gap-2 pt-2">
            <Button type="submit" data-save-email class="pointer-coarse:min-h-11" :disabled="!canSaveEmail">
              {{ saveEmail.isPending.value && !isRemovingPending ? 'Saving…' : 'Save email' }}
            </Button>
            <Button
              v-if="currentEmail"
              type="button"
              variant="outline"
              data-remove-email
              class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
              :disabled="saveEmail.isPending.value"
              @click="confirmRemoveOpen = true"
            >
              Remove email
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>

  <ConfirmDialog
    v-model:open="confirmRemoveOpen"
    variant="destructive"
    title="Remove email address?"
    description="This removes email sign-in, account recovery, security alerts, and offline digest delivery for your account."
    confirm-label="Remove email"
    confirming-label="Removing…"
    :busy="saveEmail.isPending.value"
    confirm-test-id="confirm-remove-email"
    @confirm="confirmRemoveEmail"
  />

  <Dialog v-model:open="reverifyOpen">
    <DialogContent data-email-reverify-dialog class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-md">
      <DialogHeader>
        <DialogTitle class="flex items-center gap-2">
          <ShieldCheck class="size-5 text-primary" aria-hidden="true" />
          Verify your identity
        </DialogTitle>
        <DialogDescription>
          {{ isRemovingPending ? 'Confirm your identity to remove your email address.' : 'Confirm your identity to save your email address.' }}
        </DialogDescription>
      </DialogHeader>

      <div v-if="signInQuery.isPending.value" class="flex items-center gap-2 py-4 text-sm text-muted-foreground">
        <Spinner />
        Loading sign-in methods…
      </div>

      <div v-else class="flex flex-col gap-4">
        <div v-if="canReverifyPasskey || canReverifyOidc" class="flex flex-wrap gap-2">
          <Button v-if="canReverifyPasskey" type="button" variant="outline" class="min-h-11 sm:min-h-9" data-email-reverify-passkey :disabled="reverifyBusy !== null" @click="doReverifyPasskey">
            <Spinner v-if="reverifyBusy === 'passkey'" data-icon="inline-start" />
            <KeyRound v-else data-icon="inline-start" aria-hidden="true" />
            Verify with passkey
          </Button>
          <Button v-if="canReverifyOidc" type="button" variant="outline" class="min-h-11 sm:min-h-9" data-email-reverify-oidc :disabled="reverifyBusy !== null" @click="doReverifyOidc">
            <Spinner v-if="reverifyBusy === 'oidc'" data-icon="inline-start" />
            Verify with {{ oidcQuery.data.value?.providerDisplayName ?? 'single sign-on' }}
          </Button>
        </div>

        <form v-if="canReverifyPassword" data-email-reverify-password-form class="flex flex-col gap-3" @submit.prevent="doReverifyPassword">
          <Field>
            <FieldLabel for="email-reverify-password">Current password</FieldLabel>
            <SecretInput id="email-reverify-password" v-model="reverifyPasswordText" autocomplete="current-password" required />
          </Field>
          <Field v-if="Boolean(signInQuery.data.value?.totpEnabled)">
            <FieldLabel for="email-reverify-totp">Authenticator or recovery code</FieldLabel>
            <Input
              id="email-reverify-totp"
              v-model="reverifyTotpCode"
              data-email-reverify-totp
              class="font-mono"
              autocorrect="off"
              autocapitalize="characters"
              spellcheck="false"
              maxlength="15"
              placeholder="123456 or XXXXX-XXXXX"
              required
            />
          </Field>
          <div class="flex flex-wrap gap-2">
            <Button type="submit" class="min-h-11 sm:min-h-9" :disabled="reverifyBusy !== null">
              <Spinner v-if="reverifyBusy === 'password'" data-icon="inline-start" />
              {{ isRemovingPending ? 'Verify and remove email' : 'Verify and save email' }}
            </Button>
            <Button type="button" variant="ghost" class="min-h-11 sm:min-h-9" :disabled="reverifyBusy !== null" @click="reverifyOpen = false">
              Cancel
            </Button>
          </div>
        </form>

        <p v-if="!canReverifyPasskey && !canReverifyPassword && !canReverifyOidc" class="text-sm text-muted-foreground">
          No interactive verification method is available here. Sign out and sign back in, then try again.
        </p>

        <p v-if="reverifyError" data-email-reverify-error role="alert" class="text-sm font-semibold text-destructive">
          {{ reverifyError }}
        </p>
      </div>
    </DialogContent>
  </Dialog>
</template>
