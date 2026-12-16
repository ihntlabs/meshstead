<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed, defineAsyncComponent } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useQueryTab } from '@/shared/lib/useQueryTab'
import { keys } from '@/shared/query/keys'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import { listSkillsUnread } from '../skillsApi'

const KnowledgePage = defineAsyncComponent(() => import('@/features/knowledge/pages/KnowledgePage.vue'))
const MemoriesPage = defineAsyncComponent(() => import('./MemoriesPage.vue'))
const SkillsPage = defineAsyncComponent(() => import('./SkillsPage.vue'))

const unreadQuery = useQuery({
  queryKey: keys.skills.unread(),
  queryFn: listSkillsUnread,
  retry: false,
})
const unreadSkills = computed(() => (unreadQuery.data.value ?? []).reduce((sum, u) => sum + u.count, 0))

const tabs = computed<PageTab[]>(() => [
  { id: 'knowledge', label: 'Knowledge' },
  { id: 'memory', label: 'Memory' },
  { id: 'skills', label: 'Skills', badge: unreadSkills.value || undefined },
])

const activeTab = useQueryTab(tabs)
</script>

<template>
  <AdminPage
    title="Memory & Skills"
    description="Manage your knowledge collections, agent memory, and skills."
    :wide="activeTab === 'knowledge'"
  >
    <PageTabs v-model="activeTab" :tabs="tabs" label="Memory & Skills sections" />
    <KnowledgePage v-if="activeTab === 'knowledge'" />
    <SkillsPage v-else-if="activeTab === 'skills'" />
    <MemoriesPage v-else />
  </AdminPage>
</template>
