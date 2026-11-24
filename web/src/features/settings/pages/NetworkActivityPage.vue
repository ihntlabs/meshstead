<script setup lang="ts">
import { Globe } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { listAgents } from '@/features/admin/api'
import { useChat } from '@/features/chat/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Empty, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { listNetworkActivity, type NetworkActivityGitUse, type NetworkActivityRow } from '../networkActivityApi'
import { networkSize } from '../networkSize'

// The page is read-only: nothing here changes what the server holds, so nothing invalidates the answer and nothing is re-fetched on a
// timer. The record is 30 days long, so a page open for a while is not going to gain a block of its own accord.
const chat = useChat()
const activityQuery = useQuery({ queryKey: keys.networkActivity.mine(), queryFn: listNetworkActivity })
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const data = computed(() => activityQuery.data.value)

const agentName = (id: string) => agentsQuery.data.value?.find((a) => a.id === id)?.displayName ?? id

/**
 * The room's name from the directory the page already holds. The answer carries ids only, so a room that is not there — one the
 * person left, or one the directory has not read yet — is named "A room" rather than by its id, which means nothing to a person.
 */
const roomName = (id: string) => chat.rooms.find((r) => r.id === id)?.name ?? 'A room'

const clock = new Intl.DateTimeFormat('en-GB', { hour: '2-digit', minute: '2-digit' })
const day = new Intl.DateTimeFormat('en-US', { month: 'short', day: 'numeric' })
const startOfDay = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()

/** When the command's window closed, in the viewer's own zone: "Today 14:02", "Yesterday 14:02", otherwise "Nov 12 14:02". */
function when(iso: string): string {
  const closed = new Date(iso)
  const days = Math.round((startOfDay(new Date()) - startOfDay(closed)) / 86_400_000)
  if (days === 0) return `Today ${clock.format(closed)}`
  if (days === 1) return `Yesterday ${clock.format(closed)}`
  return `${day.format(closed)} ${clock.format(closed)}`
}

/**
 * One row as one line: where it went, then either the refusal's own sentence or what moved. The host is the server's text and is
 * written as it came - for a name that carried a key that is "(a name carrying a key)", which is never a destination to link or
 * resolve - and every sentence here is the server's, so nothing is composed with v-html.
 */
function rowLine(row: NetworkActivityRow): string {
  const target = `${row.host}:${row.port}`
  if (row.refused !== null) return `${target} · refused: ${row.refused}`
  const moved = `${target} · ${row.count} connection${row.count === 1 ? '' : 's'} · sent ${networkSize(row.up)} · received ${networkSize(row.down)}`
  return row.cut === null ? moved : `${moved} · ${row.cut}`
}

/**
 * One Git use as one line: the provider, the account, the operation and the repository (a request may name none, and that part is then
 * left out), then the request count. The server's own
 * words say "brokered request": the entry is the broker's attempt, never that Git accepted a ref or a push completed. Every part is
 * the server's text and is written as it came, so nothing is composed with v-html.
 */
function gitUseLine(use: NetworkActivityGitUse): string {
  const requests = `${use.requests} brokered request${use.requests === 1 ? '' : 's'}`
  const parts = [use.kind, use.account, use.operation, use.repository, requests]
  return parts.filter((part) => part !== '').join(' · ')
}

const error = computed(() => {
  const e = activityQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'The network activity could not be loaded.'
})
</script>

<template>
  <AdminPage title="Network activity" description="What your agents' commands connected to, from your own workspaces and the rooms you are in. Only the address and how much went each way are kept, never what was sent; a credentialed Git provider attempt also names the provider, account, repository when there is one, and operation, under the same visibility. Kept for 30 days.">
    <!-- Outside the chain below, so a failed first load can show why without the empty state beside it, and a failed refetch never hides the list. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <div v-if="activityQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading network activity">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>
    <Empty v-else-if="data && !data.blocks.length" data-empty class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Globe class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No network activity in the last 30 days.</EmptyTitle>
      </EmptyHeader>
    </Empty>
    <div v-else-if="data" class="flex flex-col gap-4">
      <ul class="flex flex-col gap-4">
        <!-- The server sends the blocks newest first and the page says nothing about their order, so they stay in it. -->
        <li v-for="block in data.blocks" :key="block.id" data-block class="flex flex-col gap-2 rounded-2xl border bg-card p-4 shadow-soft">
          <p class="break-words text-sm font-semibold">
            {{ when(block.closedAt) }} · {{ agentName(block.agent) }} · {{ block.private ? 'Private' : roomName(block.roomId) }} · <RouterLink class="text-primary underline-offset-4 hover:underline" :to="`/rooms/${block.roomId}/threads/${block.threadId}`">Open chat</RouterLink>
          </p>
          <div class="flex flex-col gap-1 text-sm">
            <p v-for="(row, n) in block.rows" :key="n" data-row class="break-words text-muted-foreground">{{ rowLine(row) }}</p>
            <p v-if="block.more > 0" data-more class="break-words text-muted-foreground">and {{ block.more }} more host{{ block.more === 1 ? '' : 's' }} · sent {{ networkSize(block.moreUp) }} · received {{ networkSize(block.moreDown) }}</p>
            <p v-for="(use, n) in block.gitUses" :key="`git-${n}`" data-git-use class="break-words text-muted-foreground">{{ gitUseLine(use) }}</p>
            <p v-if="block.moreGitUses > 0" data-more-git-uses class="break-words text-muted-foreground">and {{ block.moreGitUses }} more Git use{{ block.moreGitUses === 1 ? '' : 's' }} not listed</p>
            <p v-if="block.refused > 0" data-refused class="text-muted-foreground">{{ block.refused }} refused</p>
          </div>
        </li>
      </ul>
      <p v-if="data.capped" data-capped role="status" class="rounded-2xl border bg-card px-4 py-3 text-sm shadow-soft">Showing the newest 200.</p>
    </div>
  </AdminPage>
</template>
