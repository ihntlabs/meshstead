<script setup lang="ts">
import { ArrowLeft } from '@lucide/vue'
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import { useSession } from '@/features/auth/store'
import { nouns, sentenceCase } from '@/shared/nouns'
import { orgLinks, personalLinks } from './settingsNav'

withDefaults(defineProps<{ showBack?: boolean }>(), { showBack: true })

const session = useSession()
/** The admin section is headed by the org's own name; the noun stands in until it has one. */
const personal = computed(() => personalLinks.filter((l) => !(l.notForGuests && session.me?.role === 'Guest')))
const orgHeading = computed(() => session.me?.orgName?.trim() || sentenceCase(nouns.org))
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
      Back to chats
    </RouterLink>
    <nav aria-label="Settings" class="flex flex-col gap-0.5">
      <div class="px-3 pt-3 pb-1 text-xs font-semibold tracking-wide text-muted-foreground uppercase">You</div>
      <RouterLink
        v-for="link in personal"
        :key="link.to"
        :to="link.to"
        class="group/link flex min-h-10 items-center gap-3 rounded-xl px-3 text-sm text-sidebar-foreground transition-colors hover:bg-sidebar-accent/70 pointer-coarse:min-h-11"
        active-class="bg-sidebar-accent font-semibold text-primary shadow-soft"
      >
        <component :is="link.icon" class="size-4 opacity-75 transition-transform group-hover/link:scale-110" />
        {{ link.label }}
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
