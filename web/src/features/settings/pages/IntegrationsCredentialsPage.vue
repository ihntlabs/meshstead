<script setup lang="ts">
import { computed, defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { isPluginEnabled } from '@/features/auth/api'
import { useSession } from '@/features/auth/store'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'

const ChannelsPage = defineAsyncComponent(() => import('./ChannelsPage.vue'))
const ConnectionsPage = defineAsyncComponent(() => import('./ConnectionsPage.vue'))
const MailCalPage = defineAsyncComponent(() => import('./MailCalPage.vue'))

const session = useSession()
const mailCalEnabled = computed(() => isPluginEnabled(session.me, 'mail_calendar'))

const tabs = computed<PageTab[]>(() => [
  { id: 'connections', label: 'Connections' },
  { id: 'channels', label: 'Channels' },
  ...(mailCalEnabled.value ? [{ id: 'mail-cal', label: 'Mail & Calendar' }] : []),
])

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    :wide="activeTab === 'channels'"
    title="Connected Accounts"
    :description="
      mailCalEnabled
        ? 'Manage your connected services, messaging channels, and mail and calendar accounts.'
        : 'Manage your connected services and messaging channels.'
    "
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Connected Accounts sections" />
    <ChannelsPage v-if="activeTab === 'channels'" />
    <MailCalPage v-else-if="mailCalEnabled && activeTab === 'mail-cal'" />
    <ConnectionsPage v-else />
  </AdminPage>
</template>
