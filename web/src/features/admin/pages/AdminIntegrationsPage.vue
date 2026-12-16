<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import { nouns } from '@/shared/nouns'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import AdminPage from '../components/AdminPage.vue'

const ChannelsAdminPage = defineAsyncComponent(() => import('./ChannelsAdminPage.vue'))
const IntegrationsPage = defineAsyncComponent(() => import('./IntegrationsPage.vue'))
const OAuthAppsTab = defineAsyncComponent(() => import('./OAuthAppsTab.vue'))
const WebhooksTab = defineAsyncComponent(() => import('./WebhooksTab.vue'))

const tabs: PageTab[] = [
  { id: 'plugins', label: 'Plugins & MCP' },
  { id: 'bots', label: 'Messaging bots' },
  { id: 'oauth', label: 'OAuth apps' },
  { id: 'webhooks', label: 'Webhooks' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    :wide="activeTab === 'bots'"
    title="Integrations & Bots"
    :description="`Manage ${nouns.org} plugins, MCP servers, messaging bots, OAuth apps, and inbound webhooks.`"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Integrations & Bots sections" />
    <ChannelsAdminPage v-if="activeTab === 'bots'" />
    <OAuthAppsTab v-else-if="activeTab === 'oauth'" />
    <WebhooksTab v-else-if="activeTab === 'webhooks'" />
    <IntegrationsPage v-else />
  </AdminPage>
</template>
