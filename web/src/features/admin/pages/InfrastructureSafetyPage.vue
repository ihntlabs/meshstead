<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import { nouns } from '@/shared/nouns'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import AdminPage from '../components/AdminPage.vue'

const LanBridgesTab = defineAsyncComponent(() => import('./LanBridgesTab.vue'))
const NetworkPage = defineAsyncComponent(() => import('./NetworkPage.vue'))
const SandboxPage = defineAsyncComponent(() => import('./SandboxPage.vue'))
const StandingApprovalsPage = defineAsyncComponent(() => import('./StandingApprovalsPage.vue'))

const tabs: PageTab[] = [
  { id: 'sandbox', label: 'Sandbox' },
  { id: 'network', label: 'Network rules' },
  { id: 'lan-bridges', label: 'LAN bridges' },
  { id: 'approvals', label: 'Approvals' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Infrastructure & Safety"
    :description="`Manage sandbox isolation, network rules, LAN bridges, and ${nouns.org} standing approvals.`"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Infrastructure & Safety sections" />
    <NetworkPage v-if="activeTab === 'network'" />
    <LanBridgesTab v-else-if="activeTab === 'lan-bridges'" />
    <StandingApprovalsPage v-else-if="activeTab === 'approvals'" />
    <SandboxPage v-else />
  </AdminPage>
</template>
