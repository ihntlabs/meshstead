<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'

const ApiKeysPage = defineAsyncComponent(() => import('./ApiKeysPage.vue'))
const BrowserProfilesPage = defineAsyncComponent(() => import('./BrowserProfilesPage.vue'))
const SecretsPage = defineAsyncComponent(() => import('./SecretsPage.vue'))

const tabs: PageTab[] = [
  { id: 'secrets', label: 'Secrets' },
  { id: 'api-keys', label: 'API keys' },
  { id: 'browser-profiles', label: 'Browser profiles' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Secrets & API Keys"
    description="Manage your sealed secrets for commands and scheduled jobs, and personal API keys for external tools."
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Secrets & API Keys sections" />
    <ApiKeysPage v-if="activeTab === 'api-keys'" />
    <BrowserProfilesPage v-else-if="activeTab === 'browser-profiles'" />
    <SecretsPage v-else />
  </AdminPage>
</template>
