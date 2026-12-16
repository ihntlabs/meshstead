<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed, defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import { keys } from '@/shared/query/keys'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import { getJobsInboxUnread } from '../jobsApi'

const ApprovalsPage = defineAsyncComponent(() => import('./ApprovalsPage.vue'))
const JobsPage = defineAsyncComponent(() => import('./JobsPage.vue'))
const NetworkActivityPage = defineAsyncComponent(() => import('./NetworkActivityPage.vue'))

const jobsUnreadQuery = useQuery({
  queryKey: keys.jobs.unread(),
  queryFn: getJobsInboxUnread,
  retry: false,
})
const unreadJobs = computed(() => jobsUnreadQuery.data.value?.count ?? 0)

const tabs = computed<PageTab[]>(() => [
  { id: 'jobs', label: 'Jobs', badge: unreadJobs.value || undefined },
  { id: 'approvals', label: 'Approvals' },
  { id: 'activity', label: 'Network activity' },
])

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Jobs & Safety"
    description="Manage scheduled and arrival jobs, personal standing approvals, and outbound network activity."
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Jobs & Safety sections" />
    <ApprovalsPage v-if="activeTab === 'approvals'" />
    <NetworkActivityPage v-else-if="activeTab === 'activity'" />
    <JobsPage v-else />
  </AdminPage>
</template>
