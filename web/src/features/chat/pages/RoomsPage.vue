<script setup lang="ts">
import { Button } from '@/shared/ui/button'
import { useRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import PorchLight from '@/shared/ui/PorchLight.vue'

const session = useSession()
const router = useRouter()

async function signOut() {
  await session.signOut()
  await router.replace('/signin')
}
</script>

<template>
  <main class="mx-auto flex max-w-3xl flex-col gap-6 px-4 py-10">
    <div class="flex items-center gap-4">
      <PorchLight :size="32" start-lit />
      <h1 class="font-serif text-2xl font-semibold">Hello, {{ session.me?.displayName }}</h1>
      <Button class="ml-auto" variant="outline" size="sm" @click="signOut">Sign out</Button>
    </div>
  </main>
</template>
