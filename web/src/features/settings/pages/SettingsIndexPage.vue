<script setup lang="ts">
import { useMediaQuery } from '@vueuse/core'
import { computed, watch } from 'vue'
import { useRouter } from 'vue-router'
import SettingsNav from '@/app/SettingsNav.vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import { nouns } from '@/shared/nouns'

const router = useRouter()
const session = useSession()
const isDesktop = useMediaQuery('(min-width: 1024px)')
const description = computed(() =>
  session.me?.role === 'Admin'
    ? `Personal settings and ${nouns.org} administration.`
    : 'Manage your personal account, connected services, devices, memory, and jobs.',
)

watch(
  isDesktop,
  (desktop) => {
    if (desktop) void router.replace('/settings/account')
  },
  { immediate: true },
)
</script>

<template>
  <AdminPage
    v-if="!isDesktop"
    title="Settings"
    :description="description"
    back="chats"
  >
    <div class="rounded-2xl border bg-card p-2">
      <SettingsNav :show-back="false" />
    </div>
  </AdminPage>
</template>
