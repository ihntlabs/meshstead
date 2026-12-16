<script setup lang="ts">
import { KeyRound } from '@lucide/vue'
import { computed, onMounted, ref } from 'vue'
import { ApiError } from '@/shared/api/client'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Spinner } from '@/shared/ui/spinner'
import { getInvite, type InviteInfo, registerPassword, registerPasskey } from '../api'
import { INVITE_INVALID, passkeyErrorMessage, problemMessage } from '../messages'

/**
 * The two ways to set up a sign-in from an invite: a passkey, or a name and password. Asks the server about the invite first (whether
 * the person already has a name, and one to suggest), and emits `done` once they are signed in.
 */
const props = defineProps<{ inviteCode: string }>()
const emit = defineEmits<{ done: []; loaded: [info: InviteInfo] }>()

const invite = ref<InviteInfo | null>(null)
const isReset = computed(() => Boolean(invite.value?.isRecovery || invite.value?.hasName))
const name = ref('')
const email = ref('')
const password = ref('')
const busy = ref<'passkey' | 'password' | null>(null)
const error = ref('')

/** True while the invite could not be read for a reason other than its being unusable, so asking again may work. */
const canRetry = ref(false)
const asking = ref(false)

// After setup the invite exists only in this page's memory: a lookup that fails for any reason but a 403 must be retryable here,
// or the first admin would have no way in.
async function askInvite() {
  asking.value = true
  error.value = ''
  canRetry.value = false
  try {
    invite.value = await getInvite(props.inviteCode)
    name.value = invite.value.suggested
    emit('loaded', invite.value)
  } catch (e) {
    const unusable = e instanceof ApiError && e.status === 403
    error.value = unusable ? INVITE_INVALID : problemMessage(e)
    canRetry.value = !unusable
  } finally {
    asking.value = false
  }
}

onMounted(askInvite)

async function run(way: 'passkey' | 'password', step: () => Promise<void>, message: (e: unknown) => string) {
  busy.value = way
  error.value = ''
  try {
    await step()
    emit('done')
  } catch (e) {
    error.value = message(e)
  } finally {
    busy.value = null
  }
}

function detectTimeZone(): string | undefined {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || undefined
  } catch {
    return undefined
  }
}

const withPasskey = () => run('passkey', () => registerPasskey(props.inviteCode, detectTimeZone(), !isReset.value && !invite.value?.hasEmail ? email.value.trim() || null : null), (e) => passkeyErrorMessage(e, 'create'))

const withPassword = () =>
  run(
    'password',
    // A person who already has a name sends none; the server keeps theirs.
    () => registerPassword(props.inviteCode, invite.value?.hasName ? null : name.value.trim(), password.value, detectTimeZone(), !isReset.value && !invite.value?.hasEmail ? email.value.trim() || null : null),
    (e) => (e instanceof ApiError && e.status === 403 ? INVITE_INVALID : problemMessage(e)),
  )
</script>

<template>
  <div class="flex flex-col gap-6">
    <p class="font-serif text-lg text-muted-foreground">
      {{ isReset ? 'Set up a new passkey or password to sign back in.' : 'Choose a sign-in method.' }}
    </p>
    <Alert v-if="error" variant="destructive"><AlertDescription>{{ error }}</AlertDescription></Alert>
    <Button v-if="!invite && canRetry" type="button" size="lg" variant="outline" :disabled="asking" @click="askInvite">
      <Spinner v-if="asking" data-icon="inline-start" />
      Try again
    </Button>
    <template v-if="invite">
      <Alert v-if="invite.ssoOnly && !invite.isRecovery" data-sso-only-invite>
        <AlertDescription class="flex flex-col gap-2">
          <span>This organization requires single sign-on. Local passkey and password registration is disabled.</span>
          <RouterLink to="/signin" class="font-medium underline underline-offset-4">Go to sign in</RouterLink>
        </AlertDescription>
      </Alert>

      <template v-else>
        <Alert v-if="invite.isRecovery" data-recovery-invite>
          <AlertDescription>
            Your existing account and data stay intact. Add a new passkey or password to regain access and sign out older sessions.
          </AlertDescription>
        </Alert>

        <form data-way="password" class="flex flex-col gap-6" @submit.prevent="withPassword">
          <Field v-if="!isReset && !invite.hasEmail">
            <FieldLabel for="invite-email">Email (optional)</FieldLabel>
            <Input id="invite-email" v-model="email" type="email" autocomplete="email" maxlength="254" placeholder="you@example.com" />
            <FieldDescription>Optional. Used for account recovery, security alerts, and sign-in once verified.</FieldDescription>
          </Field>

          <div class="flex flex-col gap-2">
            <Button type="button" size="lg" data-way="passkey" :disabled="busy !== null" @click="withPasskey">
              <Spinner v-if="busy === 'passkey'" data-icon="inline-start" />
              <KeyRound v-else data-icon="inline-start" />
              {{ isReset ? 'Add a new passkey' : 'Create passkey' }}
            </Button>
            <p class="text-sm text-muted-foreground">Use your device's passkey (fingerprint, face, or PIN).</p>
          </div>

          <div class="flex flex-col gap-4">
            <h2 class="font-serif text-lg font-semibold">
              {{ isReset ? 'Or set a new password' : 'Or username and password' }}
            </h2>
            <p v-if="invite.hasName && invite.name" data-kept-name class="text-sm text-muted-foreground">
              Username: <span class="font-mono">{{ invite.name }}</span>
            </p>
            <FieldGroup>
              <Field v-if="!invite.hasName">
                <FieldLabel for="invite-name">Username</FieldLabel>
                <Input id="invite-name" v-model="name" autocomplete="username" autocapitalize="none" spellcheck="false" maxlength="32" required />
              </Field>
              <Field>
                <FieldLabel for="invite-password">{{ isReset ? 'New password' : 'Password' }}</FieldLabel>
                <SecretInput
                  id="invite-password"
                  v-model="password"
                  autocomplete="new-password"
                  maxlength="128"
                  show-label="Show password"
                  hide-label="Hide password"
                  required
                />
                <FieldDescription>At least 10 characters.</FieldDescription>
              </Field>
            </FieldGroup>
            <Button type="submit" size="lg" variant="outline" :disabled="busy !== null">
              <Spinner v-if="busy === 'password'" data-icon="inline-start" />
              {{ isReset ? 'Reset password & sign in' : 'Create account' }}
            </Button>
          </div>
        </form>
      </template>
    </template>
  </div>
</template>
