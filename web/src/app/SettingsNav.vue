<script setup lang="ts">
import { ArrowLeft } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import { useSession } from '@/features/auth/store'
import { getJobsInboxUnread } from '@/features/settings/jobsApi'
import { listSkillsUnread } from '@/features/settings/skillsApi'
import { nouns, sentenceCase } from '@/shared/nouns'
import { keys } from '@/shared/query/keys'
import { orgLinks, personalLinks } from './settingsNav'

withDefaults(defineProps<{ showBack?: boolean }>(), { showBack: true })

const session = useSession()
/** The admin section is headed by the org's own name; the noun stands in until it has one. */
const orgHeading = computed(() => session.me?.orgName?.trim() || sentenceCase(nouns.org))
// What the agents changed in their own skills since the person last looked. A count that can't be read shows nothing.
const unread = useQuery({ queryKey: keys.skills.unread(), queryFn: listSkillsUnread })
const unreadSkills = computed(() => (unread.data.value ?? []).reduce((sum, u) => sum + u.count, 0))
// Completed scheduled runs waiting in the Jobs Inbox. A count that can't be read shows nothing.
const jobsUnreadQuery = useQuery({ queryKey: keys.jobs.unread(), queryFn: getJobsInboxUnread, retry: false })
const unreadJobs = computed(() => jobsUnreadQuery.data.value?.count ?? 0)
</script>

<template>
  <div class="flex flex-col gap-0.5">
    <RouterLink
      v-if="showBack"
      to="/"
      class="group/link flex min-h-10 items-center gap-3 rounded-xl px-3 text-sm text-sidebar-foreground transition-colors hover:bg-sidebar-accent/70 pointer-coarse:min-h-11"
      active-class="bg-sidebar-accent font-semibold text-primary shadow-soft"
    >
      <ArrowLeft class="size-4 opacity-75 transition-transform group-hover/link:scale-110" />
      Back to rooms
    </RouterLink>
    <nav aria-label="Settings" class="flex flex-col gap-0.5">
      <div class="px-3 pt-3 pb-1 text-xs font-semibold tracking-wide text-muted-foreground uppercase">Personal</div>
      <RouterLink
        v-for="link in personalLinks"
        :key="link.to"
        :to="link.to"
        class="group/link flex min-h-10 items-center gap-3 rounded-xl px-3 text-sm text-sidebar-foreground transition-colors hover:bg-sidebar-accent/70 pointer-coarse:min-h-11"
        active-class="bg-sidebar-accent font-semibold text-primary shadow-soft"
      >
        <component :is="link.icon" class="size-4 opacity-75 transition-transform group-hover/link:scale-110" />
        {{ link.label }}
        <span v-if="link.to === '/settings/jobs' && unreadJobs > 0" data-unread-jobs class="ml-auto rounded-full bg-primary px-2 text-xs font-semibold text-primary-foreground" :aria-label="`${unreadJobs} unread`">{{ unreadJobs }}</span>
        <span v-if="link.to === '/settings/memory' && unreadSkills > 0" data-unread-skills class="ml-auto rounded-full bg-primary px-2 text-xs font-semibold text-primary-foreground" :aria-label="`${unreadSkills} new`">{{ unreadSkills }}</span>
      </RouterLink>
      <template v-if="session.me?.role === 'Admin'">
        <div class="px-3 pt-3 pb-1 text-xs font-semibold tracking-wide text-muted-foreground uppercase">{{ orgHeading }}</div>
        <RouterLink
          v-for="link in orgLinks"
          :key="link.to"
          :to="link.to"
          class="group/link flex min-h-10 items-center gap-3 rounded-xl px-3 text-sm text-sidebar-foreground transition-colors hover:bg-sidebar-accent/70 pointer-coarse:min-h-11"
          active-class="bg-sidebar-accent font-semibold text-primary shadow-soft"
        >
          <component :is="link.icon" class="size-4 opacity-75 transition-transform group-hover/link:scale-110" />
          {{ link.label }}
        </RouterLink>
      </template>
    </nav>
  </div>
</template>
