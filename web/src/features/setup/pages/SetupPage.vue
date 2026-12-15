<script setup lang="ts">
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { onMounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import SignInChooser from '@/features/auth/components/SignInChooser.vue'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import { completeSetup } from '../api'
import SetupQuickStart from '../components/SetupQuickStart.vue'

const SETUP_TOKEN_KEY = 'meshstead.setup.token'
const SETUP_QUICKSTART_KEY = 'meshstead.setup.quickstart'

function readSession(key: string): string {
  try {
    return window.sessionStorage.getItem(key) ?? ''
  } catch {
    return ''
  }
}

function writeSession(key: string, value: string) {
  try {
    window.sessionStorage.setItem(key, value)
  } catch {
    // Ignore storage errors in restricted browsing modes.
  }
}

function removeSession(key: string) {
  try {
    window.sessionStorage.removeItem(key)
  } catch {
    // Ignore storage errors in restricted browsing modes.
  }
}

const router = useRouter()
const session = useSession()

const hashToken = new URLSearchParams(location.hash.slice(1)).get('token')
if (hashToken) writeSession(SETUP_TOKEN_KEY, hashToken)

/** From the setup link's fragment (`/setup#token=...`) or stashed in sessionStorage across reloads. */
const token = ref(hashToken ?? readSession(SETUP_TOKEN_KEY))
const orgName = ref('')
const yourName = ref('')
const email = ref('')
const busy = ref(false)
const error = ref('')
/** Set once the org exists; the page then offers the ways to sign in, and a failed one can be retried without re-running setup. */
const inviteCode = ref('')
/** Shown right after the first admin signs in so they can connect a provider and jump straight into chat (or skip). */
const showQuickStart = ref(readSession(SETUP_QUICKSTART_KEY) === '1')

function setupError(e: unknown): string {
  if (e instanceof ApiError && e.status === 403) return 'This setup link has expired or is invalid. Generate a new one with setup-link.'
  if (e instanceof ApiError && e.status === 409) return 'Meshstead is already set up. Sign in instead.'
  if (e instanceof ApiError && e.status === 400) return e.message
  return `Setup failed: ${e instanceof Error ? e.message : 'unknown error'}.`
}

// The link carries the secret in its fragment, which never reaches a server or its logs. The page has it
// now; take it out of the address bar and history.
onMounted(() => {
  if (location.hash) history.replaceState(null, '', '/setup')
})

function detectTimeZone(): string | undefined {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || undefined
  } catch {
    return undefined
  }
}

async function submit() {
  busy.value = true
  error.value = ''
  try {
    inviteCode.value = (await completeSetup(token.value, orgName.value, yourName.value, detectTimeZone(), email.value.trim() || null)).inviteCode
    removeSession(SETUP_TOKEN_KEY)
  } catch (e) {
    if (e instanceof ApiError && (e.status === 403 || e.status === 409)) removeSession(SETUP_TOKEN_KEY)
    error.value = setupError(e)
  } finally {
    busy.value = false
  }
}

async function signedIn() {
  session.setupFinished()
  await session.load(true)
  writeSession(SETUP_QUICKSTART_KEY, '1')
  showQuickStart.value = true
}

async function quickStartDone(roomId: string) {
  removeSession(SETUP_QUICKSTART_KEY)
  await router.replace(`/rooms/${encodeURIComponent(roomId)}`)
}

async function skipQuickStart() {
  removeSession(SETUP_QUICKSTART_KEY)
  await router.replace('/')
}
</script>

<template>
  <AuthLayout :wide="showQuickStart">
    <SetupQuickStart v-if="showQuickStart" @done="quickStartDone" @skip="skipQuickStart" />
    <div v-else-if="inviteCode" class="flex flex-col gap-6">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">Set up Meshstead</h1>
      </div>
      <SignInChooser :invite-code="inviteCode" @done="signedIn" />
    </div>
    <form v-else-if="token" class="flex flex-col gap-6" @submit.prevent="submit">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">Set up Meshstead</h1>
        <p class="font-serif text-lg text-muted-foreground">
          Create the first admin account. You can invite members after setup.
        </p>
      </div>
      <Alert v-if="error" variant="destructive"><AlertDescription>{{ error }}</AlertDescription></Alert>
      <FieldGroup>
        <Field>
          <FieldLabel for="org">Organization name</FieldLabel>
          <Input id="org" v-model="orgName" placeholder="Acme Corp" maxlength="100" required />
        </Field>
        <Field>
          <FieldLabel for="name">Your name</FieldLabel>
          <Input id="name" v-model="yourName" autocomplete="given-name" maxlength="100" required />
        </Field>
        <Field>
          <FieldLabel for="setup-email">Email (optional)</FieldLabel>
          <Input id="setup-email" v-model="email" type="email" autocomplete="email" maxlength="254" placeholder="you@example.com" />
          <FieldDescription>Optional. Used for account recovery and security alerts when system email is enabled.</FieldDescription>
        </Field>
      </FieldGroup>
      <Button type="submit" size="lg" :disabled="busy">
        <Spinner v-if="busy" data-icon="inline-start" />
        Set up
      </Button>
    </form>
    <div v-else class="flex flex-col gap-6">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">Set up Meshstead</h1>
      </div>
      <Alert>
        <AlertDescription>
          Open the setup link from the server log. To print it again, run
          <code class="font-mono text-sm">cd deploy &amp;&amp; docker compose exec core dotnet Meshstead.Web.dll setup-link</code>.
        </AlertDescription>
      </Alert>
    </div>
  </AuthLayout>
</template>
