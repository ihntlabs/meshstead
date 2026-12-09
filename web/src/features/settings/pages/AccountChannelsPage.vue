<script setup lang="ts">
import { computed, defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'

const ChannelsAdminPage = defineAsyncComponent(() => import('@/features/admin/pages/ChannelsAdminPage.vue'))
const ApiKeysPage = defineAsyncComponent(() => import('./ApiKeysPage.vue'))
const ChannelsPage = defineAsyncComponent(() => import('./ChannelsPage.vue'))
const NotificationsPage = defineAsyncComponent(() => import('./NotificationsPage.vue'))
const ProfileSettingsPage = defineAsyncComponent(() => import('./ProfileSettingsPage.vue'))
const SignInSettingsPage = defineAsyncComponent(() => import('./SignInSettingsPage.vue'))

const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')

const tabs = computed<PageTab[]>(() => {
  const base: PageTab[] = [
    { id: 'profile', label: 'Profile' },
    { id: 'sign-in', label: 'Sign-in' },
    { id: 'notifications', label: 'Notifications' },
    { id: 'channels', label: 'Channels' },
    { id: 'api-keys', label: 'API keys' },
  ]
  if (isAdmin.value) base.push({ id: 'org-channels', label: 'Organization bots' })
  return base
})

const activeTab = useQueryTab(tabs)
const wide = computed(() => activeTab.value === 'channels' || activeTab.value === 'org-channels')
</script>

<template>
  <AdminPage
    :wide="wide"
    title="Account & Channels"
    description="Manage your profile, how you sign in, browser push notifications, messaging channels, and personal API keys."
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Account & Channels sections" />
    <NotificationsPage v-if="activeTab === 'notifications'" />
    <ChannelsPage v-else-if="activeTab === 'channels'" />
    <ApiKeysPage v-else-if="activeTab === 'api-keys'" />
    <ChannelsAdminPage v-else-if="isAdmin && activeTab === 'org-channels'" />
    <SignInSettingsPage v-else-if="activeTab === 'sign-in'" />
    <ProfileSettingsPage v-else />
  </AdminPage>
</template>
