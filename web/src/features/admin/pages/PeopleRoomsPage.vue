<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import { nouns } from '@/shared/nouns'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import AdminPage from '../components/AdminPage.vue'

const GroupsSection = defineAsyncComponent(() => import('../components/GroupsSection.vue'))
const PeoplePage = defineAsyncComponent(() => import('./PeoplePage.vue'))
const RoomsAdminPage = defineAsyncComponent(() => import('./RoomsAdminPage.vue'))

const tabs: PageTab[] = [
  { id: 'people', label: 'Members' },
  { id: 'groups', label: 'Groups' },
  { id: 'rooms', label: 'Rooms' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Members & Rooms"
    :description="`Manage ${nouns.org} members, groups, and shared rooms.`"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Members & Rooms sections" />
    <RoomsAdminPage v-if="activeTab === 'rooms'" />
    <GroupsSection v-else-if="activeTab === 'groups'" />
    <PeoplePage v-else />
  </AdminPage>
</template>
