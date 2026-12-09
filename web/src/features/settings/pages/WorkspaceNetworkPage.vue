<script setup lang="ts">
import { computed, defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'

const NetworkPage = defineAsyncComponent(() => import('@/features/admin/pages/NetworkPage.vue'))
const SandboxPage = defineAsyncComponent(() => import('@/features/admin/pages/SandboxPage.vue'))
const NetworkActivityPage = defineAsyncComponent(() => import('./NetworkActivityPage.vue'))

const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')

const tabs = computed<PageTab[]>(() =>
  isAdmin.value
    ? [
        { id: 'activity', label: 'Network activity' },
        { id: 'sandbox', label: 'Sandbox' },
        { id: 'network', label: 'Network rules' },
      ]
    : [{ id: 'activity', label: 'Network activity' }],
)

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Workspace & Network"
    description="Review outbound network activity and manage sandbox isolation and network rules."
  >
    <PageTabs v-if="tabs.length > 1" v-model="activeTab" :tabs="tabs" label="Workspace & Network sections" />
    <SandboxPage v-if="isAdmin && activeTab === 'sandbox'" />
    <NetworkPage v-else-if="isAdmin && activeTab === 'network'" />
    <NetworkActivityPage v-else />
  </AdminPage>
</template>
