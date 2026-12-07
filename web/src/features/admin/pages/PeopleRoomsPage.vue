<script setup lang="ts">
import { nouns } from '@/shared/nouns'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import AdminPage from '../components/AdminPage.vue'
import GroupsSection from '../components/GroupsSection.vue'
import SsoAdminTab from '../components/SsoAdminTab.vue'
import PeoplePage from './PeoplePage.vue'
import RoomsAdminPage from './RoomsAdminPage.vue'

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
