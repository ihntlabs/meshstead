<script setup lang="ts">
import { computed, defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'

const IntegrationsPage = defineAsyncComponent(() => import('@/features/admin/pages/IntegrationsPage.vue'))
const LanBridgesTab = defineAsyncComponent(() => import('@/features/admin/pages/LanBridgesTab.vue'))
const OAuthAppsTab = defineAsyncComponent(() => import('@/features/admin/pages/OAuthAppsTab.vue'))
const WebhooksTab = defineAsyncComponent(() => import('@/features/admin/pages/WebhooksTab.vue'))
const ConnectionsPage = defineAsyncComponent(() => import('./ConnectionsPage.vue'))
const MailCalPage = defineAsyncComponent(() => import('./MailCalPage.vue'))
const SecretsPage = defineAsyncComponent(() => import('./SecretsPage.vue'))

const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')

const tabs = computed<PageTab[]>(() => {
  const base: PageTab[] = [
    { id: 'connections', label: 'Connections' },
    { id: 'secrets', label: 'Secrets' },
    { id: 'mail-cal', label: 'Mail & Calendar' },
  ]
  if (isAdmin.value) {
    base.push({ id: 'plugins', label: 'Plugins & MCP' })
    base.push({ id: 'lan-bridges', label: 'LAN Bridges' })
    base.push({ id: 'oauth', label: 'OAuth apps' })
    base.push({ id: 'webhooks', label: 'Webhooks' })
  }
  return base
})

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Integrations & Credentials"
    description="Manage connected services, secrets, mail and calendar accounts, plugins, and MCP servers."
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Integrations & Credentials sections" />
    <SecretsPage v-if="activeTab === 'secrets'" />
    <MailCalPage v-else-if="activeTab === 'mail-cal'" />
    <IntegrationsPage v-else-if="isAdmin && activeTab === 'plugins'" />
    <LanBridgesTab v-else-if="isAdmin && activeTab === 'lan-bridges'" />
    <OAuthAppsTab v-else-if="isAdmin && activeTab === 'oauth'" />
    <WebhooksTab v-else-if="isAdmin && activeTab === 'webhooks'" />
    <ConnectionsPage v-else />
  </AdminPage>
</template>
