<script setup lang="ts">
import { computed } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import ExternalMemoryCard from '@/features/admin/components/ExternalMemoryCard.vue'
import { useSession } from '@/features/auth/store'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import MemoriesPage from './MemoriesPage.vue'
import SkillsPage from './SkillsPage.vue'

const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')

const tabs = computed<PageTab[]>(() => {
  const base: PageTab[] = [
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
    title="Memory & Skills"
    description="What your agents remember from your conversations, and the reusable skills they have learned."
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Memory & Skills sections" />
    <ExternalMemoryCard v-if="activeTab === 'external-memory' && isAdmin" />
    <SkillsPage v-else-if="activeTab === 'skills'" />
    <MemoriesPage v-else />
  </AdminPage>
</template>
