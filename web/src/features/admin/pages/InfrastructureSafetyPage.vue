<script setup lang="ts">
import { defineAsyncComponent } from 'vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import { nouns } from '@/shared/nouns'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import AdminPage from '../components/AdminPage.vue'

const ExternalHostsTab = defineAsyncComponent(() => import('./ExternalHostsTab.vue'))
const NetworkPage = defineAsyncComponent(() => import('./NetworkPage.vue'))
const SandboxPage = defineAsyncComponent(() => import('./SandboxPage.vue'))
const StandingApprovalsPage = defineAsyncComponent(() => import('./StandingApprovalsPage.vue'))

const tabs: PageTab[] = [
  { id: 'sandbox', label: 'Sandbox' },
  { id: 'hosts', label: 'Hosts & bridges' },
  { id: 'network', label: 'Network rules' },
  { id: 'approvals', label: 'Approvals' },
]

const activeTab = useQueryTab(tabs, { 'lan-bridges': 'hosts' })
</script>

<template>
  <AdminPage
    title="Infrastructure & Safety"
    :description="`Manage sandbox isolation, external hosts & bridges, network rules, and ${nouns.org} standing approvals.`"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Infrastructure & Safety sections" />
    <ExternalHostsTab v-if="activeTab === 'hosts'" />
    <NetworkPage v-else-if="activeTab === 'network'" />
    <StandingApprovalsPage v-else-if="activeTab === 'approvals'" />
    <SandboxPage v-else />
  </AdminPage>
</template>
