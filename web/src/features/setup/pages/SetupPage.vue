<script setup lang="ts">
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { Field, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { onMounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import SignInChooser from '@/features/auth/components/SignInChooser.vue'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import { completeSetup } from '../api'

const router = useRouter()
const session = useSession()

/** From the setup link's fragment (`/setup#token=...`). Empty when the page was opened without one. */
const token = ref(new URLSearchParams(location.hash.slice(1)).get('token') ?? '')
const orgName = ref('')
const yourName = ref('')
const busy = ref(false)
const error = ref('')
/** Set once the org exists; the page then offers the ways to sign in, and a failed one can be retried without re-running setup. */
const inviteCode = ref('')

function setupError(e: unknown): string {
  if (e instanceof ApiError && e.status === 403) return "That setup link has expired or isn't valid. Print a new one with setup-link."
  if (e instanceof ApiError && e.status === 409) return 'Meshstead is already set up here. Sign in instead.'
  if (e instanceof ApiError && e.status === 400) return e.message
  return `Setup didn't finish: ${e instanceof Error ? e.message : 'unknown error'}.`
}

// The link carries the secret in its fragment, which never reaches a server or its logs. The page has it
// now; take it out of the address bar and history.
onMounted(() => {
  if (location.hash) history.replaceState(null, '', '/setup')
})

async function submit() {
  busy.value = true
  error.value = ''
  try {
    inviteCode.value = (await completeSetup(token.value, orgName.value, yourName.value)).inviteCode
  } catch (e) {
    error.value = setupError(e)
  } finally {
    busy.value = false
  }
}

async function signedIn() {
  session.setupFinished()
  await session.load(true)
  await router.replace('/')
}
</script>

<template>
  <AuthLayout>
    <div v-if="inviteCode" class="flex flex-col gap-6">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">Set up Meshstead</h1>
      </div>
      <SignInChooser :invite-code="inviteCode" @done="signedIn" />
    </div>
    <form v-else-if="token" class="flex flex-col gap-6" @submit.prevent="submit">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">Set up Meshstead</h1>
        <p class="font-serif text-lg text-muted-foreground">
          You'll be the first person here and its admin. After this, you can invite everyone else.
        </p>
      </div>
      <Alert v-if="error" variant="destructive"><AlertDescription>{{ error }}</AlertDescription></Alert>
      <FieldGroup>
        <Field>
          <FieldLabel for="org">What should we call your organization, circle or team?</FieldLabel>
          <Input id="org" v-model="orgName" placeholder="Maple Street, or Acme Ltd" maxlength="100" required />
        </Field>
        <Field>
          <FieldLabel for="name">Your name</FieldLabel>
          <Input id="name" v-model="yourName" autocomplete="given-name" maxlength="100" required />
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
