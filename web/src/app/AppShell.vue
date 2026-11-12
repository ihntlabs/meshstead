<script setup lang="ts">
import { Activity, Box, ChevronsUpDown, KeyRound, LogOut, Settings2, Sparkles, Users } from '@lucide/vue'
import { onMounted } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import RoomList from '@/features/chat/components/RoomList.vue'
import { useChat } from '@/features/chat/store'
import { cn } from '@/shared/lib/utils'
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

/** `sidebarOnly`: on phones, the sidebar is the whole page (the room list). */
defineProps<{ sidebarOnly?: boolean; answering?: boolean }>()

const session = useSession()
const chat = useChat()
const router = useRouter()

onMounted(() => {
  if (!chat.rooms.length) void chat.loadDirectory()
})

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
]
</script>

<template>
  <div class="flex h-dvh overflow-hidden">
    <aside
      :class="cn(
        'flex-col border-r bg-sidebar text-sidebar-foreground',
        sidebarOnly ? 'flex w-full lg:w-72' : 'hidden lg:flex lg:w-72',
      )"
    >
      <div class="flex items-center gap-3 px-5 pt-[max(1.25rem,env(safe-area-inset-top))] pb-4">
        <BrandMark :size="38" :answering="answering" />
        <div class="flex min-w-0 flex-col">
          <span class="font-serif text-[1.3rem] leading-tight font-semibold tracking-[-0.01em]">Meshstead</span>
          <span class="truncate text-sm text-muted-foreground">{{ session.me?.circleName }}</span>
        </div>
      </div>

      <div class="min-h-0 flex-1 overflow-y-auto px-2 py-2">
        <RoomList @open-room="(id) => router.push(`/rooms/${id}`)" @open-agent="openAgent" />
      </div>

      <div class="flex flex-col gap-0.5 border-t border-sidebar-border px-2 pt-2 pb-[max(0.75rem,env(safe-area-inset-bottom))]">
        <template v-if="session.me?.role === 'Admin'">
          <RouterLink
            v-for="link in adminLinks"
            :key="link.to"
            :to="link.to"
            class="flex min-h-10 items-center gap-3 rounded-xl px-3 text-sm text-sidebar-foreground transition-colors hover:bg-sidebar-accent/70 pointer-coarse:min-h-11"
            active-class="bg-sidebar-accent font-semibold text-primary shadow-soft"
          >
            <component :is="link.icon" class="size-4 opacity-75" />
            {{ link.label }}
          </RouterLink>
        </template>
        <DropdownMenu>
          <DropdownMenuTrigger as-child>
            <button class="mt-1 flex min-h-12 items-center gap-3 rounded-xl px-2.5 text-left transition-colors hover:bg-sidebar-accent/70 aria-expanded:bg-sidebar-accent">
              <SpeakerAvatar :name="session.me?.displayName ?? ''" />
              <span class="min-w-0 flex-1 truncate font-semibold">{{ session.me?.displayName }}</span>
              <ChevronsUpDown class="size-4 text-muted-foreground" />
            </button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="start" class="w-56">
            <DropdownMenuLabel>{{ session.me?.displayName }}</DropdownMenuLabel>
            <DropdownMenuSeparator />
            <DropdownMenuGroup>
              <DropdownMenuItem @select="signOut">
                <LogOut />
                Sign out
              </DropdownMenuItem>
            </DropdownMenuGroup>
          </DropdownMenuContent>
        </DropdownMenu>
      </div>
    </aside>

    <main v-if="!sidebarOnly || $slots.default" :class="cn('min-w-0 flex-1 flex-col', sidebarOnly ? 'hidden lg:flex' : 'flex')">
      <slot />
    </main>
  </div>
</template>
