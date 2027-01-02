<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'

const NotificationsPage = defineAsyncComponent(() => import('./NotificationsPage.vue'))
const ProfileSettingsPage = defineAsyncComponent(() => import('./ProfileSettingsPage.vue'))
const SignInSettingsPage = defineAsyncComponent(() => import('./SignInSettingsPage.vue'))
const MyUsageTab = defineAsyncComponent(() => import('../components/MyUsageTab.vue'))

const tabs: PageTab[] = [
  { id: 'profile', label: 'Profile' },
  { id: 'sign-in', label: 'Sign-in' },
  { id: 'notifications', label: 'Notifications' },
  { id: 'usage', label: 'Usage' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Account & Security"
    description="Manage your profile, sign-in methods, notifications, and personal model usage."
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Account & Security sections" />
    <NotificationsPage v-if="activeTab === 'notifications'" />
    <SignInSettingsPage v-else-if="activeTab === 'sign-in'" />
    <MyUsageTab v-else-if="activeTab === 'usage'" />
    <ProfileSettingsPage v-else />
  </AdminPage>
</template>
