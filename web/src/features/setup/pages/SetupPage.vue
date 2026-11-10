<script setup lang="ts">
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { ref } from 'vue'
import { useRouter } from 'vue-router'
import { registerPasskey } from '@/features/auth/api'
import { passkeyErrorMessage } from '@/features/auth/messages'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import { completeSetup } from '../api'

const router = useRouter()
const session = useSession()

const token = ref('')
const circleName = ref('')
const yourName = ref('')
const busy = ref(false)
const error = ref('')
/** Set once the circle exists, so a failed passkey step can be retried without re-running setup. */
const inviteCode = ref('')

function setupError(e: unknown): string {
  if (e instanceof ApiError && e.status === 403) return "That setup token doesn't match. Copy it again from the server log or the setup-token file."
  if (e instanceof ApiError && e.status === 409) return 'Porchlight is already set up here. Sign in instead.'
  if (e instanceof ApiError && e.status === 400) return e.message
  return `Setup didn't finish: ${e instanceof Error ? e.message : 'unknown error'}.`
}

async function submit() {
  busy.value = true
  error.value = ''
  try {
    if (!inviteCode.value) inviteCode.value = (await completeSetup(token.value.trim(), circleName.value, yourName.value)).inviteCode
  } catch (e) {
    error.value = setupError(e)
    busy.value = false
    return
  }
  try {
    await registerPasskey(inviteCode.value)
    session.setupFinished()
    await session.load(true)
    await router.replace('/')
  } catch (e) {
    error.value = passkeyErrorMessage(e, 'create')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <AuthLayout>
    <form class="flex flex-col gap-6" @submit.prevent="submit">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2rem] leading-tight font-semibold">Set up Porchlight</h1>
        <p class="font-serif text-lg text-muted-foreground">
          You'll be the first person here and its admin. After this, you can invite everyone else.
        </p>
      </div>
      <Alert v-if="error" variant="destructive"><AlertDescription>{{ error }}</AlertDescription></Alert>
      <FieldGroup v-if="!inviteCode">
        <Field>
          <FieldLabel for="token">Setup token</FieldLabel>
          <Input id="token" v-model="token" autocomplete="off" spellcheck="false" required />
          <FieldDescription>It's in the server log, and in the data folder as setup-token.</FieldDescription>
        </Field>
        <Field>
          <FieldLabel for="circle">What should we call your group?</FieldLabel>
          <Input id="circle" v-model="circleName" placeholder="The Johnsons" maxlength="100" required />
        </Field>
        <Field>
          <FieldLabel for="name">Your name</FieldLabel>
          <Input id="name" v-model="yourName" autocomplete="given-name" maxlength="100" required />
        </Field>
      </FieldGroup>
      <Button type="submit" size="lg" :disabled="busy">
        <Spinner v-if="busy" data-icon="inline-start" />
        {{ inviteCode ? 'Create my passkey' : 'Set up and create my passkey' }}
      </Button>
    </form>
  </AuthLayout>
</template>
