<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import { nouns } from '@/shared/nouns'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import AdminPage from '../components/AdminPage.vue'

const AuditLogTab = defineAsyncComponent(() => import('../components/AuditLogTab.vue'))
const OrgSettingsTab = defineAsyncComponent(() => import('../components/OrgSettingsTab.vue'))
const SsoAdminTab = defineAsyncComponent(() => import('../components/SsoAdminTab.vue'))
const SystemEmailTab = defineAsyncComponent(() => import('../components/SystemEmailTab.vue'))

const tabs: PageTab[] = [
  { id: 'general', label: 'General' },
  { id: 'sso', label: 'Single sign-on' },
  { id: 'system-email', label: 'System email' },
  { id: 'audit', label: 'Audit log' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Organization & Access"
    :description="`Manage ${nouns.org} settings, single sign-on, system email, and security audit logs.`"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Organization & Access sections" />
    <SsoAdminTab v-if="activeTab === 'sso'" />
    <SystemEmailTab v-else-if="activeTab === 'system-email'" />
    <AuditLogTab v-else-if="activeTab === 'audit'" />
    <OrgSettingsTab v-else />
  </AdminPage>
</template>
