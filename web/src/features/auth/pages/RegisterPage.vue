<script setup lang="ts">
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import { KeyRound } from '@lucide/vue'
import { computed, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import { registerPasskey } from '../api'
import { INVITE_INVALID, passkeyErrorMessage } from '../messages'
import { useSession } from '../store'

const route = useRoute()
const router = useRouter()
const session = useSession()

const code = computed(() => (typeof route.query.code === 'string' ? route.query.code : ''))
const busy = ref(false)
const error = ref(code.value ? '' : INVITE_INVALID)

async function create() {
  if (!code.value) return
  busy.value = true
  error.value = ''
  try {
    await registerPasskey(code.value)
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
    <form class="flex flex-col gap-6" @submit.prevent="create">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">You're invited in</h1>
        <p class="font-serif text-lg text-muted-foreground">
          Meshstead signs you in with a passkey instead of a password. Your phone or computer will ask for your fingerprint,
          face or PIN, and that's all you'll need from now on.
        </p>
      </div>
      <Alert v-if="error" variant="destructive"><AlertDescription>{{ error }}</AlertDescription></Alert>
      <Button type="submit" size="lg" :disabled="busy || !code">
        <Spinner v-if="busy" data-icon="inline-start" />
        <KeyRound v-else data-icon="inline-start" />
        Create my passkey
      </Button>
    </form>
  </AuthLayout>
</template>
