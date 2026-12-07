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
  { id: 'people', label: 'People' },
  { id: 'groups', label: 'Groups' },
  { id: 'rooms', label: 'Shared rooms' },
  { id: 'sso', label: 'Single sign-on' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="People & Rooms"
    :description="`Everyone in your ${nouns.org}, invite links, and shared rooms where people talk with agents together.`"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="People & Rooms sections" />
    <RoomsAdminPage v-if="activeTab === 'rooms'" />
    <GroupsSection v-else-if="activeTab === 'groups'" />
    <SsoAdminTab v-else-if="activeTab === 'sso'" />
    <PeoplePage v-else />
  </AdminPage>
</template>
