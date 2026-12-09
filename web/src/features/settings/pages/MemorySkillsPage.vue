<script setup lang="ts">
import { computed, defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'

const ExternalMemoryCard = defineAsyncComponent(() => import('@/features/admin/components/ExternalMemoryCard.vue'))
const MemoryReconciliationCard = defineAsyncComponent(() => import('@/features/admin/components/MemoryReconciliationCard.vue'))
const KnowledgePage = defineAsyncComponent(() => import('@/features/knowledge/pages/KnowledgePage.vue'))
const MemoriesPage = defineAsyncComponent(() => import('./MemoriesPage.vue'))
const SkillsPage = defineAsyncComponent(() => import('./SkillsPage.vue'))

const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')

const tabs = computed<PageTab[]>(() => {
  const base: PageTab[] = [
    { id: 'knowledge', label: 'Knowledge' },
    { id: 'memory', label: 'Memory' },
    { id: 'skills', label: 'Skills' },
  ]
  if (isAdmin.value) {
    base.push({ id: 'external-memory', label: 'External memory' })
  }
  return base
})

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Knowledge, Memory & Skills"
    description="Manage knowledge collections, agent memory, skills, and external memory providers."
    :wide="activeTab === 'knowledge'"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Knowledge, Memory & Skills sections" />
    <ExternalMemoryCard v-if="activeTab === 'external-memory' && isAdmin" />
    <KnowledgePage v-else-if="activeTab === 'knowledge'" />
    <SkillsPage v-else-if="activeTab === 'skills'" />
    <div v-else class="space-y-6">
      <MemoryReconciliationCard v-if="isAdmin" />
      <MemoriesPage />
    </div>
  </AdminPage>
</template>
