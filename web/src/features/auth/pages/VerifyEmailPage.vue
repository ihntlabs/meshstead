<script setup lang="ts">
import { useQueryClient } from '@tanstack/vue-query'
import { CheckCircle2, MailCheck } from '@lucide/vue'
import { computed, shallowRef } from 'vue'
import { useRoute } from 'vue-router'
import { keys } from '@/shared/query/keys'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { verifyEmailToken } from '../api'
import { problemMessage } from '../messages'
import { useSession } from '../store'

const route = useRoute()
const queryClient = useQueryClient()
const session = useSession()

const token = computed(() => (typeof route.query.token === 'string' ? route.query.token.trim() : ''))
const busy = shallowRef(false)
const verifiedEmail = shallowRef<string | null>(null)
const error = shallowRef('')

const returnTo = computed(() => (session.me ? '/settings/account?tab=profile' : '/signin'))
const returnLabel = computed(() => (session.me ? 'Back to profile settings' : 'Go to sign in'))

async function confirmVerification() {
  if (!token.value || busy.value) return
  busy.value = true
  error.value = ''
  try {
    const result = await verifyEmailToken(token.value)
    verifiedEmail.value = result.email
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.profile.email() }),
      queryClient.invalidateQueries({ queryKey: keys.profile.emailDigest() }),
    ])
  } catch (e) {
    error.value = problemMessage(e)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <AuthLayout>
    <div class="flex flex-col gap-6">
      <div class="flex flex-col gap-2">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">Verify email</h1>
        <p class="font-serif text-lg text-muted-foreground">
          Confirm your email address for sign-in, account recovery, and security alerts.
        </p>
      </div>

      <Alert v-if="!token" variant="destructive" data-verify-email-error>
        <AlertDescription>This verification link is missing a token.</AlertDescription>
      </Alert>

      <div
        v-else-if="verifiedEmail"
        data-verify-email-success
        class="flex flex-col gap-3 rounded-2xl border border-status-success/40 bg-status-success/10 px-4 py-4 text-sm"
      >
        <div class="flex items-center gap-2 font-semibold text-status-success">
          <CheckCircle2 class="size-5 shrink-0" aria-hidden="true" />
          <span>Email verified</span>
        </div>
        <p class="text-foreground">
          <span class="font-mono font-medium">{{ verifiedEmail }}</span> is now verified on your account.
        </p>
      </div>

      <template v-else>
        <Alert v-if="error" variant="destructive" data-verify-email-error>
          <AlertDescription>{{ error }}</AlertDescription>
        </Alert>

        <Button
          type="button"
          size="lg"
          data-confirm-verify-email
          :disabled="busy"
          @click="confirmVerification"
        >
          <Spinner v-if="busy" data-icon="inline-start" />
          <MailCheck v-else data-icon="inline-start" aria-hidden="true" />
          Confirm email address
        </Button>
      </template>

      <RouterLink :to="returnTo" class="text-sm font-medium text-primary underline underline-offset-4">
        {{ returnLabel }}
      </RouterLink>
    </div>
  </AuthLayout>
</template>
