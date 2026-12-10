<script setup lang="ts">
import { KeyRound, ShieldCheck } from '@lucide/vue'
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import { Button } from '@/shared/ui/button'
import { Field, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Spinner } from '@/shared/ui/spinner'
import { signInWithPasskey, signInWithPassword } from '../api'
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
const oidcStatus = ref<OidcPublicStatus | null>(null)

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

async function run(way: 'passkey' | 'password', step: () => Promise<void>, message: (e: unknown) => string) {
  busy.value = way
  error.value = ''
  try {
    await step()
    await session.load(true)
    const next = safeNext()
    await router.replace(next)
  } catch (e) {
    error.value = message(e)
  } finally {
    busy.value = null
  }
}

const withPasskey = () => run('passkey', signInWithPasskey, (e) => passkeyErrorMessage(e, 'use'))

async function withPassword() {
  await run('password', () => signInWithPassword(name.value, password.value), problemMessage)
  // A refused password is typed again, not edited.
  if (error.value) password.value = ''
}
</script>

<template>
  <AuthLayout>
    <div class="flex flex-col gap-6">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">Sign in</h1>
        <p class="font-serif text-lg text-muted-foreground">
          {{ isSsoOnly ? 'Sign in with your organization’s single sign-on provider.' : 'Sign in with a passkey or your username and password.' }}
        </p>
      </div>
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
                  <FieldLabel for="signin-name">Username</FieldLabel>
                  <Input id="signin-name" v-model="name" autocomplete="username" autocapitalize="none" spellcheck="false" required />
                </Field>
                <Field>
                  <FieldLabel for="signin-password">Password</FieldLabel>
                  <Input id="signin-password" v-model="password" type="password" autocomplete="current-password" required />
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
      <p v-if="!isSsoOnly" class="text-sm text-muted-foreground">Have an invite link? Open it to create your account.</p>
    </div>
  </AuthLayout>
</template>
