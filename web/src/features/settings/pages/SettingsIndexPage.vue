<script setup lang="ts">
import SettingsNav from '@/app/SettingsNav.vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { nouns } from '@/shared/nouns'
</script>

<template>
  <AdminPage title="Settings" :description="`Personal settings and ${nouns.org} administration.`" back="chats">
    <div class="rounded-2xl border bg-card p-2">
      <SettingsNav :show-back="false" />
    </div>
  </AdminPage>
</template>
