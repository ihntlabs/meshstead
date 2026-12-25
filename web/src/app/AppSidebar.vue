<script setup lang="ts">
import { Check, ChevronsUpDown, Copy, Kanban, LayoutGrid, ListChecks, LogOut, Settings } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import RoomList from '@/features/chat/components/RoomList.vue'
import ActivePreviewsWidget from '@/features/chat/components/ActivePreviewsWidget.vue'
import { useChat } from '@/features/chat/store'
import { greeting } from '@/shared/lib/greeting'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuGroup,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/shared/ui/dropdown-menu'
import BrandMark from '@/shared/ui/BrandMark.vue'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import SettingsNav from './SettingsNav.vue'
import { isSettingsPath } from './settingsNav'
import ThemeMenu from './ThemeMenu.vue'
import OnboardingChecklist from '@/features/admin/components/OnboardingChecklist.vue'

/**
 * Everything in the sidebar: the brand, the rooms (or the settings menu on a settings or admin
 * page) and the account menu. It is the left column on a wide screen, the whole first page on a
 * phone (`home`), and the phone's drawer.
 */
defineProps<{ answering?: boolean; loading?: boolean; home?: boolean }>()

const session = useSession()
const chat = useChat()
const route = useRoute()
const router = useRouter()

const hello = computed(() =>
  session.me?.displayName ? `${greeting()}, ${session.me.displayName}` : greeting(),
)
const { copy: copyVersionText, copied: versionCopied } = useClipboard({ legacy: true, copiedDuring: 1500 })
const appVersionLabel = computed(() => (session.me?.appVersion ? `Meshstead ${session.me.appVersion}` : null))

async function openAgent(agentId: string) {
  const roomId = await chat.openPrivateRoom(agentId)
  await router.push(`/rooms/${roomId}`)
}

async function openPerson(personId: string) {
  const roomId = await chat.openDirectRoom(personId)
  await router.push(`/rooms/${roomId}`)
}

async function signOut() {
  await session.signOut()
  await router.replace('/signin')
}
</script>

<template>
  <div class="flex min-h-0 flex-1 flex-col">
    <div class="flex items-center gap-3 px-5 pt-[max(1.25rem,env(safe-area-inset-top))] pb-4">
      <BrandMark :size="38" :answering="answering" />
      <div class="flex min-w-0 flex-col">
        <span class="font-serif text-[1.3rem] leading-tight font-semibold tracking-[-0.01em]">Meshstead</span>
        <span class="truncate text-sm text-muted-foreground">{{ session.me?.orgName }}</span>
      </div>
    </div>

    <div class="min-h-0 flex-1 overflow-y-auto px-2 py-2">
      <SettingsNav v-if="isSettingsPath(route?.path ?? '')" />
      <template v-else>
        <p v-if="home" class="px-3 pt-1 pb-5 font-serif text-[1.625rem] leading-tight font-semibold tracking-[-0.01em] text-balance lg:hidden">{{ hello }}</p>
        <div v-if="home" class="mb-3 px-1 lg:hidden">
          <OnboardingChecklist />
        </div>
        <div class="mb-3 flex flex-col gap-0.5 px-1">
          <button
            type="button"
            class="flex min-h-10 w-full items-center gap-3 rounded-xl px-2.5 py-1.5 text-left text-[0.95rem] transition-colors pointer-coarse:min-h-11"
            :class="route?.path?.startsWith('/boards') ? 'bg-sidebar-accent font-semibold text-sidebar-accent-foreground shadow-soft' : 'text-sidebar-foreground hover:bg-sidebar-accent/70'"
            @click="router.push('/boards')"
          >
            <Kanban class="size-4 shrink-0" aria-hidden="true" />
            <span class="truncate">Work boards</span>
          </button>
          <button
            type="button"
            class="flex min-h-10 w-full items-center gap-3 rounded-xl px-2.5 py-1.5 text-left text-[0.95rem] transition-colors pointer-coarse:min-h-11"
            :class="route?.path?.startsWith('/lists') ? 'bg-sidebar-accent font-semibold text-sidebar-accent-foreground shadow-soft' : 'text-sidebar-foreground hover:bg-sidebar-accent/70'"
            @click="router.push('/lists')"
          >
            <ListChecks class="size-4 shrink-0" aria-hidden="true" />
            <span class="truncate">Lists</span>
          </button>
          <button
            type="button"
            class="flex min-h-10 w-full items-center gap-3 rounded-xl px-2.5 py-1.5 text-left text-[0.95rem] transition-colors pointer-coarse:min-h-11"
            :class="route?.path?.startsWith('/apps') ? 'bg-sidebar-accent font-semibold text-sidebar-accent-foreground shadow-soft' : 'text-sidebar-foreground hover:bg-sidebar-accent/70'"
            @click="router.push('/apps')"
          >
            <LayoutGrid class="size-4 shrink-0" aria-hidden="true" />
            <span class="truncate">Apps</span>
          </button>
        </div>
        <RoomList :loading="loading" @open-room="(id) => router.push(`/rooms/${id}`)" @open-agent="openAgent" @open-person="openPerson" />
      </template>
    </div>

    <div class="flex flex-col gap-0.5 border-t border-sidebar-border px-2 pt-2 pb-[max(0.75rem,env(safe-area-inset-bottom))]">
      <ActivePreviewsWidget />
      <DropdownMenu>
        <DropdownMenuTrigger as-child>
          <button type="button" class="mt-1 flex min-h-12 items-center gap-3 rounded-xl px-2.5 text-left transition-colors hover:bg-sidebar-accent/70 aria-expanded:bg-sidebar-accent">
            <SpeakerAvatar :name="session.me?.displayName ?? ''" :presence="chat.presenceOf(session.me?.personId)" />
            <span class="min-w-0 flex-1 truncate font-semibold">{{ session.me?.displayName }}</span>
            <ChevronsUpDown class="size-4 text-muted-foreground" />
          </button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="start" class="w-60 rounded-2xl p-1.5">
          <DropdownMenuLabel class="flex flex-col gap-0.5 px-2 py-1.5">
            <span class="text-sm font-semibold text-popover-foreground">{{ session.me?.displayName }}</span>
            <span>{{ session.me?.role }} in {{ session.me?.orgName }}</span>
          </DropdownMenuLabel>
          <DropdownMenuSeparator />
          <DropdownMenuGroup>
            <DropdownMenuItem class="min-h-9 gap-2.5 px-2 pointer-coarse:min-h-11" @select="router.push('/settings')">
              <Settings />
              Settings
            </DropdownMenuItem>
          </DropdownMenuGroup>
          <DropdownMenuSeparator />
          <ThemeMenu />
          <DropdownMenuSeparator />
          <DropdownMenuGroup>
            <DropdownMenuItem class="min-h-9 gap-2.5 px-2 pointer-coarse:min-h-11" @select="signOut">
              <LogOut />
              Sign out
            </DropdownMenuItem>
          </DropdownMenuGroup>
        </DropdownMenuContent>
      </DropdownMenu>
      <button
        v-if="appVersionLabel"
        type="button"
        data-app-version
        class="mt-0.5 flex min-h-7 w-full items-center justify-between gap-2 rounded-lg px-2.5 py-1 text-left font-mono text-[0.7rem] text-muted-foreground tabular-nums transition-colors hover:bg-sidebar-accent/70 hover:text-sidebar-foreground pointer-coarse:min-h-11"
        :aria-label="versionCopied ? 'Copied Meshstead version' : `Copy ${appVersionLabel}`"
        :title="`${appVersionLabel} — click to copy`"
        @click="copyVersionText(appVersionLabel)"
      >
        <span class="truncate">{{ versionCopied ? 'Copied version' : appVersionLabel }}</span>
        <Check v-if="versionCopied" class="size-3 shrink-0 text-primary" aria-hidden="true" />
        <Copy v-else class="size-3 shrink-0 opacity-60 pointer-coarse:opacity-100" aria-hidden="true" />
      </button>
    </div>
  </div>
</template>
