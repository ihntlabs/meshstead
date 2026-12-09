<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import { nouns } from '@/shared/nouns'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import AdminPage from '../components/AdminPage.vue'

const GroupsSection = defineAsyncComponent(() => import('../components/GroupsSection.vue'))
const SsoAdminTab = defineAsyncComponent(() => import('../components/SsoAdminTab.vue'))
const PeoplePage = defineAsyncComponent(() => import('./PeoplePage.vue'))
const RoomsAdminPage = defineAsyncComponent(() => import('./RoomsAdminPage.vue'))

const tabs: PageTab[] = [
  { id: 'people', label: 'Members' },
  { id: 'groups', label: 'Groups' },
  { id: 'rooms', label: 'Rooms' },
  { id: 'sso', label: 'Single sign-on' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Members & Rooms"
    :description="`Manage ${nouns.org} members, groups, rooms, and single sign-on.`"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Members & Rooms sections" />
    <RoomsAdminPage v-if="activeTab === 'rooms'" />
    <GroupsSection v-else-if="activeTab === 'groups'" />
    <SsoAdminTab v-else-if="activeTab === 'sso'" />
    <PeoplePage v-else />
  </AdminPage>
</template>
