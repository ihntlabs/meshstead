<script setup lang="ts">
import { useMediaQuery } from '@vueuse/core'
import { watch } from 'vue'
import { useRouter } from 'vue-router'
import SettingsNav from '@/app/SettingsNav.vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { nouns } from '@/shared/nouns'

const router = useRouter()
const isDesktop = useMediaQuery('(min-width: 1024px)')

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
    :description="`Personal settings and ${nouns.org} administration.`"
    back="chats"
  >
    <div class="rounded-2xl border bg-card p-2">
      <SettingsNav :show-back="false" />
    </div>
  </AdminPage>
</template>
