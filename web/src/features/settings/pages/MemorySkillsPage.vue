<script setup lang="ts">
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import MemoriesPage from './MemoriesPage.vue'
import SkillsPage from './SkillsPage.vue'

const tabs: PageTab[] = [
  { id: 'memory', label: 'Memory' },
  { id: 'skills', label: 'Skills' },
]

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Memory & Skills"
    description="What your agents remember from your conversations, and the reusable skills they have learned."
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Memory & Skills sections" />
    <SkillsPage v-if="activeTab === 'skills'" />
    <MemoriesPage v-else />
  </AdminPage>
</template>
