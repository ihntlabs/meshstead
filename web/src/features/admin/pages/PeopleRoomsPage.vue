<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import { nouns } from '@/shared/nouns'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import AdminPage from '../components/AdminPage.vue'

const AuditLogTab = defineAsyncComponent(() => import('../components/AuditLogTab.vue'))
const GroupsSection = defineAsyncComponent(() => import('../components/GroupsSection.vue'))
const OrgSettingsTab = defineAsyncComponent(() => import('../components/OrgSettingsTab.vue'))
const SsoAdminTab = defineAsyncComponent(() => import('../components/SsoAdminTab.vue'))
const SystemEmailTab = defineAsyncComponent(() => import('../components/SystemEmailTab.vue'))
const PeoplePage = defineAsyncComponent(() => import('./PeoplePage.vue'))
const RoomsAdminPage = defineAsyncComponent(() => import('./RoomsAdminPage.vue'))

const tabs: PageTab[] = [
  { id: 'people', label: 'Members' },
  { id: 'groups', label: 'Groups' },
  { id: 'rooms', label: 'Rooms' },
  { id: 'sso', label: 'Single sign-on' },
  { id: 'org', label: 'Org' },
  { id: 'system-email', label: 'System email' },
  { id: 'audit', label: 'Audit log' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Members & Rooms"
    :description="`Manage ${nouns.org} members, groups, rooms, single sign-on, email, and audit logs.`"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Members & Rooms sections" />
    <RoomsAdminPage v-if="activeTab === 'rooms'" />
    <GroupsSection v-else-if="activeTab === 'groups'" />
    <SsoAdminTab v-else-if="activeTab === 'sso'" />
    <OrgSettingsTab v-else-if="activeTab === 'org'" />
    <SystemEmailTab v-else-if="activeTab === 'system-email'" />
    <AuditLogTab v-else-if="activeTab === 'audit'" />
    <PeoplePage v-else />
  </AdminPage>
</template>
