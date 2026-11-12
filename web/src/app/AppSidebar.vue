<script setup lang="ts">
import { Activity, Box, ChevronsUpDown, KeyRound, LogOut, Settings2, ShieldCheck, Sparkles, Users } from '@lucide/vue'
import { computed } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import RoomList from '@/features/chat/components/RoomList.vue'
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
import ThemeMenu from './ThemeMenu.vue'

/**
 * Everything in the sidebar: the brand, rooms, admin pages and the account menu. It is the left
 * column on a wide screen, the whole first page on a phone (`home`), and the phone's drawer.
 */
defineProps<{ answering?: boolean; loading?: boolean; home?: boolean }>()

const session = useSession()
const chat = useChat()
const router = useRouter()

const hello = computed(() => `${greeting()}, ${session.me?.displayName ?? 'friend'}`)

async function openAgent(agentId: string) {
  const roomId = await chat.openPrivateRoom(agentId)
  await router.push(`/rooms/${roomId}`)
}

async function signOut() {
  await session.signOut()
  await router.replace('/signin')
}

const adminLinks = [
  { to: '/admin/people', label: 'People', icon: Users },
  { to: '/admin/agents', label: 'Agents', icon: Sparkles },
  { to: '/admin/providers', label: 'Model keys', icon: KeyRound },
  { to: '/admin/rooms', label: 'Shared rooms', icon: Settings2 },
  { to: '/admin/usage', label: 'Usage', icon: Activity },
  { to: '/admin/sandbox', label: 'Sandbox', icon: Box },
  { to: '/admin/approvals', label: 'Always allowed', icon: ShieldCheck },
]
</script>

<template>
  <div class="flex min-h-0 flex-1 flex-col">
    <div class="flex items-center gap-3 px-5 pt-[max(1.25rem,env(safe-area-inset-top))] pb-4">
      <BrandMark :size="38" :answering="answering" />
      <div class="flex min-w-0 flex-col">
        <span class="font-serif text-[1.3rem] leading-tight font-semibold tracking-[-0.01em]">Meshstead</span>
        <span class="truncate text-sm text-muted-foreground">{{ session.me?.circleName }}</span>
      </div>
    </div>

    <div class="min-h-0 flex-1 overflow-y-auto px-2 py-2">
      <p v-if="home" class="px-3 pt-1 pb-5 font-serif text-[1.625rem] leading-tight font-semibold tracking-[-0.01em] text-balance lg:hidden">{{ hello }}</p>
      <RoomList :loading="loading" @open-room="(id) => router.push(`/rooms/${id}`)" @open-agent="openAgent" />
    </div>

    <div class="flex flex-col gap-0.5 border-t border-sidebar-border px-2 pt-2 pb-[max(0.75rem,env(safe-area-inset-bottom))]">
      <RouterLink
        v-if="session.me"
        to="/settings/approvals"
        class="group/link flex min-h-10 items-center gap-3 rounded-xl px-3 text-sm text-sidebar-foreground transition-colors hover:bg-sidebar-accent/70 pointer-coarse:min-h-11"
        active-class="bg-sidebar-accent font-semibold text-primary shadow-soft"
      >
        <ShieldCheck class="size-4 opacity-75 transition-transform group-hover/link:scale-110" />
        Always allowed
      </RouterLink>
      <nav v-if="session.me?.role === 'Admin'" class="flex flex-col gap-0.5" aria-label="Settings">
        <RouterLink
          v-for="link in adminLinks"
          :key="link.to"
          :to="link.to"
          class="group/link flex min-h-10 items-center gap-3 rounded-xl px-3 text-sm text-sidebar-foreground transition-colors hover:bg-sidebar-accent/70 pointer-coarse:min-h-11"
          active-class="bg-sidebar-accent font-semibold text-primary shadow-soft"
        >
          <component :is="link.icon" class="size-4 opacity-75 transition-transform group-hover/link:scale-110" />
          {{ link.label }}
        </RouterLink>
      </nav>
      <DropdownMenu>
        <DropdownMenuTrigger as-child>
          <button class="mt-1 flex min-h-12 items-center gap-3 rounded-xl px-2.5 text-left transition-colors hover:bg-sidebar-accent/70 aria-expanded:bg-sidebar-accent">
            <SpeakerAvatar :name="session.me?.displayName ?? ''" />
            <span class="min-w-0 flex-1 truncate font-semibold">{{ session.me?.displayName }}</span>
            <ChevronsUpDown class="size-4 text-muted-foreground" />
          </button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="start" class="w-60 rounded-2xl p-1.5">
          <DropdownMenuLabel class="flex flex-col gap-0.5 px-2 py-1.5">
            <span class="text-sm font-semibold text-popover-foreground">{{ session.me?.displayName }}</span>
            <span>{{ session.me?.role }} in {{ session.me?.circleName }}</span>
          </DropdownMenuLabel>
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
    </div>
  </div>
</template>
