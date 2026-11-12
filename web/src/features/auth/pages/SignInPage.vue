<script setup lang="ts">
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { KeyRound } from '@lucide/vue'
import { ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import { signInWithPasskey } from '../api'
import { passkeyErrorMessage } from '../messages'
import { useSession } from '../store'

const route = useRoute()
const router = useRouter()
const session = useSession()
const busy = ref(false)
const error = ref('')

async function signIn() {
  busy.value = true
  error.value = ''
  try {
    await signInWithPasskey()
    await session.load(true)
    const next = typeof route.query.next === 'string' && route.query.next.startsWith('/') ? route.query.next : '/'
    await router.replace(next)
  } catch (e) {
    error.value = passkeyErrorMessage(e, 'use')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <AuthLayout>
    <form class="flex flex-col gap-6" @submit.prevent="signIn">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">Welcome home</h1>
        <p class="font-serif text-lg text-muted-foreground">Sign in with the passkey on this device.</p>
      </div>
      <Alert v-if="error" variant="destructive"><AlertDescription>{{ error }}</AlertDescription></Alert>
      <Button type="submit" size="lg" :disabled="busy">
        <Spinner v-if="busy" data-icon="inline-start" />
        <KeyRound v-else data-icon="inline-start" />
        Sign in with a passkey
      </Button>
      <p class="text-sm text-muted-foreground">New here? Open the invite link you were sent.</p>
    </form>
  </AuthLayout>
</template>
