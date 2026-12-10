<script setup lang="ts">
import { computed, shallowRef } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import type { InviteInfo } from '../api'
import SignInChooser from '../components/SignInChooser.vue'
import { INVITE_INVALID } from '../messages'
import { useSession } from '../store'

const route = useRoute()
const router = useRouter()
const session = useSession()

const code = computed(() => (typeof route.query.code === 'string' ? route.query.code : ''))
const inviteInfo = shallowRef<InviteInfo | null>(null)
const heading = computed(() => {
  if (inviteInfo.value?.isRecovery) return 'Recover your account'
  if (inviteInfo.value?.hasName) return 'Reset your sign-in'
  return 'Accept invitation'
})

async function signedIn() {
  await session.load(true)
  await router.replace('/')
}
</script>

<template>
  <AuthLayout>
    <div class="flex flex-col gap-6">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">{{ heading }}</h1>
      </div>
      <SignInChooser v-if="code" :invite-code="code" @loaded="inviteInfo = $event" @done="signedIn" />
      <Alert v-else variant="destructive"><AlertDescription>{{ INVITE_INVALID }}</AlertDescription></Alert>
    </div>
  </AuthLayout>
</template>
