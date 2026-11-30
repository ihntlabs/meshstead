<script setup lang="ts">
import { computed } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import AuthLayout from '@/shared/ui/AuthLayout.vue'
import SignInChooser from '../components/SignInChooser.vue'
import { INVITE_INVALID } from '../messages'
import { useSession } from '../store'

const route = useRoute()
const router = useRouter()
const session = useSession()

const code = computed(() => (typeof route.query.code === 'string' ? route.query.code : ''))

async function signedIn() {
  await session.load(true)
  await router.replace('/')
}
</script>

<template>
  <AuthLayout>
    <div class="flex flex-col gap-6">
      <div class="flex flex-col gap-3">
        <h1 class="font-serif text-[2.25rem] leading-tight font-semibold tracking-[-0.015em]">You're invited in</h1>
      </div>
      <SignInChooser v-if="code" :invite-code="code" @done="signedIn" />
      <Alert v-else variant="destructive"><AlertDescription>{{ INVITE_INVALID }}</AlertDescription></Alert>
    </div>
  </AuthLayout>
</template>
