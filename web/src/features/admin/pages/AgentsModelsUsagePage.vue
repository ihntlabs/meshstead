<script setup lang="ts">
import { nouns } from '@/shared/nouns'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import AdminPage from '../components/AdminPage.vue'
import AgentsPage from './AgentsPage.vue'
import CapabilitiesPage from './CapabilitiesPage.vue'
import ProvidersPage from './ProvidersPage.vue'
import UsagePage from './UsagePage.vue'

const tabs: PageTab[] = [
  { id: 'agents', label: 'Agents' },
  { id: 'providers', label: 'Providers' },
  { id: 'capabilities', label: 'Capabilities' },
  { id: 'usage', label: 'Usage' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Agents, Models & Usage"
    :description="`Configure ${nouns.org} agents, model providers, capabilities, and 30-day token usage.`"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Agents, Models & Usage sections" />
    <ProvidersPage v-if="activeTab === 'providers'" />
    <CapabilitiesPage v-else-if="activeTab === 'capabilities'" />
    <UsagePage v-else-if="activeTab === 'usage'" />
    <AgentsPage v-else />
  </AdminPage>
</template>
