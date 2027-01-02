<script setup lang="ts">
import { KeyRound, ShieldCheck } from '@lucide/vue'
import { computed, onMounted, ref, shallowRef, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { ApiError } from '@/shared/api/client'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import { Button } from '@/shared/ui/button'
import { Field, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Spinner } from '@/shared/ui/spinner'
import { requestRecoveryEmail, signInWithPasskey, signInWithPassword, signOut, type TotpSignInVerified } from '../api'
import TotpVerifyForm from '../components/TotpVerifyForm.vue'
import { oidcErrorMessage, passkeyErrorMessage, problemMessage } from '../messages'
import { getOidcStatus, type OidcPublicStatus } from '../oidcApi'
import { useSession } from '../store'

const route = useRoute()
const router = useRouter()
const session = useSession()
const busy = ref<'passkey' | 'password' | 'oidc' | null>(null)
const error = ref('')
const name = ref('')
const password = ref('')
const awaitingTotp = shallowRef(false)
const oidcStatus = ref<OidcPublicStatus | null>(null)
const recoveryOpen = ref(false)
const recoveryIdentifier = ref('')
const recoveryBusy = ref(false)
const recoverySent = ref(false)
const recoveryError = ref('')

const isSsoOnly = computed(() => Boolean(oidcStatus.value?.enabled && oidcStatus.value?.ssoOnly))

watch(
  () => route.query.sso_error,
  (raw) => {
    if (typeof raw === 'string' && raw.length > 0) {
      error.value = oidcErrorMessage(raw)
      const nextQuery = { ...route.query }
      delete nextQuery.sso_error
      void router.replace({ query: nextQuery })
    }
  },
  { immediate: true },
)

onMounted(() => {
  void getOidcStatus()
    .then((s) => {
      oidcStatus.value = s
    })
    .catch(() => {})
})

function safeNext(): string {
  const raw = route.query.next
  if (typeof raw !== 'string' || !raw.startsWith('/')) return '/'
  if (raw.startsWith('//') || raw.startsWith('/\\') || raw.includes('\\')) return '/'
  return raw
}

function withOidc() {
  busy.value = 'oidc'
  const next = safeNext()
  window.location.assign(`/api/auth/oidc/start?returnUrl=${encodeURIComponent(next)}`)
}

async function run(way: 'passkey' | 'password', step: () => Promise<void>, message: (e: unknown) => string): Promise<unknown> {
  busy.value = way
  error.value = ''
  try {
    await step()
    await session.load(true)
    const next = safeNext()
    await router.replace(next)
    return null
  } catch (e) {
    error.value = message(e)
    return e
  } finally {
    busy.value = null
  }
}

const withPasskey = () => run('passkey', signInWithPasskey, (e) => passkeyErrorMessage(e, 'use'))

async function withPassword() {
  busy.value = 'password'
  error.value = ''
  try {
    const result = await signInWithPassword(name.value, password.value)
    if (result?.twoFactorRequired) {
      password.value = ''
      awaitingTotp.value = true
      return
    }
    await session.load(true)
    await router.replace(safeNext())
  } catch (e) {
    error.value = problemMessage(e)
    // Clear the password only when credentials are rejected (401); keep it on transient network/5xx/rate-limit errors.
    if (e instanceof ApiError && e.status === 401) password.value = ''
  } finally {
    busy.value = null
  }
}

async function onTotpVerified(result: TotpSignInVerified) {
  if (result.usedRecoveryCode) {
    const remaining = result.remainingRecoveryCodes
    toast.info(
      typeof remaining === 'number'
        ? `Signed in with a recovery code. ${remaining} ${remaining === 1 ? 'code' : 'codes'} remaining.`
        : 'Signed in with a recovery code.',
    )
  }
  awaitingTotp.value = false
  await session.load(true)
  await router.replace(safeNext())
}

function cancelTotp() {
  awaitingTotp.value = false
  error.value = ''
  void signOut().catch(() => {})
}

function toggleRecovery() {
  recoveryOpen.value = !recoveryOpen.value
  recoveryError.value = ''
  recoverySent.value = false
}

async function submitRecovery() {
  const target = recoveryIdentifier.value.trim()
  if (!target || recoveryBusy.value) return
  recoveryBusy.value = true
  recoveryError.value = ''
  recoverySent.value = false
  try {
    await requestRecoveryEmail(target)
    recoverySent.value = true
  } catch (e) {
    recoveryError.value = problemMessage(e)
  } finally {
    recoveryBusy.value = false
  }
}
</script>

<template>
  <AuthLayout>
    <div class="flex flex-col gap-6">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">Sign in</h1>
        <p class="font-serif text-lg text-muted-foreground">
          {{ isSsoOnly ? 'Sign in with your organization’s single sign-on provider.' : 'Sign in with a passkey or your username/email and password.' }}
        </p>
      </div>
      <TotpVerifyForm v-if="awaitingTotp" @verified="onTotpVerified" @cancel="cancelTotp" />
      <template v-else>
        <Alert v-if="error" variant="destructive" data-signin-error><AlertDescription>{{ error }}</AlertDescription></Alert>
        <!-- One entry per way in; a later single sign-on button joins this list. -->
        <ul class="flex flex-col gap-6" aria-label="Sign-in options">
        <li v-if="oidcStatus?.enabled" class="flex flex-col gap-2">
          <Button type="button" size="lg" variant="secondary" data-way="oidc" :disabled="busy !== null" @click="withOidc">
            <Spinner v-if="busy === 'oidc'" data-icon="inline-start" />
            <ShieldCheck v-else data-icon="inline-start" />
            Sign in with {{ oidcStatus.displayName || 'Single sign-on' }}
          </Button>
          <p v-if="isSsoOnly" class="text-sm text-muted-foreground" data-sso-only-note>
            This organization requires single sign-on.
          </p>
        </li>
        <template v-if="!isSsoOnly">
          <li class="flex flex-col">
            <Button type="button" size="lg" data-way="passkey" :disabled="busy !== null" @click="withPasskey">
              <Spinner v-if="busy === 'passkey'" data-icon="inline-start" />
              <KeyRound v-else data-icon="inline-start" />
              Sign in with a passkey
            </Button>
          </li>
          <li>
            <form data-way="password" class="flex flex-col gap-4" @submit.prevent="withPassword">
              <FieldGroup>
                <Field>
                  <FieldLabel for="signin-name">Username or email</FieldLabel>
                  <Input id="signin-name" v-model="name" autocomplete="username" autocorrect="off" autocapitalize="none" spellcheck="false" maxlength="254" required />
                </Field>
                <Field>
                  <FieldLabel for="signin-password">Password</FieldLabel>
                  <SecretInput
                    id="signin-password"
                    v-model="password"
                    autocomplete="current-password"
                    show-label="Show password"
                    hide-label="Hide password"
                    required
                  />
                </Field>
              </FieldGroup>
              <Button type="submit" size="lg" variant="outline" :disabled="busy !== null">
                <Spinner v-if="busy === 'password'" data-icon="inline-start" />
                Sign in
              </Button>
            </form>
          </li>
        </template>
      </ul>
      <template v-if="!isSsoOnly">
        <div class="flex flex-col gap-3">
          <Button
            type="button"
            variant="link"
            class="h-auto min-h-9 justify-start px-0 text-sm text-muted-foreground"
            data-recovery-toggle
            :aria-expanded="recoveryOpen"
            @click="toggleRecovery"
          >
            Forgot password or lost passkey?
          </Button>
          <form v-if="recoveryOpen" data-way="recovery" class="flex flex-col gap-3 rounded-2xl border bg-card p-4" @submit.prevent="submitRecovery">
            <FieldGroup>
              <Field>
                <FieldLabel for="recovery-identifier">Email or username</FieldLabel>
                <Input
                  id="recovery-identifier"
                  v-model="recoveryIdentifier"
                  autocomplete="username"
                  autocapitalize="none"
                  spellcheck="false"
                  required
                />
              </Field>
            </FieldGroup>
            <Alert v-if="recoveryError" variant="destructive" data-recovery-error><AlertDescription>{{ recoveryError }}</AlertDescription></Alert>
            <Alert v-if="recoverySent" data-recovery-sent>
              <AlertDescription>
                If an account matches that email or username and has an email address on file, a recovery link has been sent.
              </AlertDescription>
            </Alert>
            <Button type="submit" variant="outline" :disabled="recoveryBusy || !recoveryIdentifier.trim()">
              <Spinner v-if="recoveryBusy" data-icon="inline-start" />
              Send recovery link
            </Button>
          </form>
        </div>
        <p class="text-sm text-muted-foreground">Have an invite link? Open it to create your account.</p>
      </template>
      </template>
    </div>
  </AuthLayout>
</template>
