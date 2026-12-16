<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'

const ChannelsPage = defineAsyncComponent(() => import('./ChannelsPage.vue'))
const ConnectionsPage = defineAsyncComponent(() => import('./ConnectionsPage.vue'))
const MailCalPage = defineAsyncComponent(() => import('./MailCalPage.vue'))

const tabs: PageTab[] = [
  { id: 'connections', label: 'Connections' },
  { id: 'channels', label: 'Channels' },
  { id: 'mail-cal', label: 'Mail & Calendar' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    :wide="activeTab === 'channels'"
    title="Connected Accounts"
    description="Manage your connected services, messaging channels, and mail and calendar accounts."
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Connected Accounts sections" />
    <ChannelsPage v-if="activeTab === 'channels'" />
    <MailCalPage v-else-if="activeTab === 'mail-cal'" />
    <ConnectionsPage v-else />
  </AdminPage>
</template>
