<script setup lang="ts">
import { computed } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import StandingApprovalsPage from '@/features/admin/pages/StandingApprovalsPage.vue'
import { useSession } from '@/features/auth/store'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import ApprovalsPage from './ApprovalsPage.vue'

const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')

const tabs = computed<PageTab[]>(() =>
  isAdmin.value
    ? [
        { id: 'yours', label: 'Personal' },
        { id: 'everyone', label: 'Organization' },
      ]
    : [{ id: 'yours', label: 'Personal' }],
)

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Safety & Approvals"
    description="Standing approvals granted to agents. High-risk actions (workspace deletion, force pushes, and repository changes) always require confirmation."
  >
    <PageTabs v-if="tabs.length > 1" v-model="activeTab" :tabs="tabs" label="Safety & Approvals sections" />
    <StandingApprovalsPage v-if="isAdmin && activeTab === 'everyone'" />
    <ApprovalsPage v-else />
  </AdminPage>
</template>
