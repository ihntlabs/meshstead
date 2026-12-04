<script setup lang="ts">
import { computed } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import IntegrationsPage from '@/features/admin/pages/IntegrationsPage.vue'
import { useSession } from '@/features/auth/store'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import ConnectionsPage from './ConnectionsPage.vue'
import SecretsPage from './SecretsPage.vue'

const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')

const tabs = computed<PageTab[]>(() => {
  const base: PageTab[] = [
    { id: 'connections', label: 'Connections' },
    { id: 'secrets', label: 'Secrets' },
  ]
  if (isAdmin.value) base.push({ id: 'plugins', label: 'Plugins & MCP' })
  return base
})

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Integrations & Credentials"
    description="Manage your connected services, saved sealed secrets, and—for admins—built-in plugins and MCP servers."
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Integrations & Credentials sections" />
    <SecretsPage v-if="activeTab === 'secrets'" />
    <IntegrationsPage v-else-if="isAdmin && activeTab === 'plugins'" />
    <ConnectionsPage v-else />
  </AdminPage>
</template>
