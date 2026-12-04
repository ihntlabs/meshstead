<script setup lang="ts">
import { Network } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, ref, useTemplateRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import { Textarea } from '@/shared/ui/textarea'
import { addNetworkEntries, listNetwork, type NetworkEntry, removeNetworkEntry } from '../api'
import AdminPage from '../components/AdminPage.vue'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why.
const list = useQuery({ queryKey: keys.network.all(), queryFn: listNetwork })
const rows = computed(() => list.data.value)

const endpointsText = ref('')
const defaultPortText = ref('')

function parseEndpointLines(raw: string): string[] {
  return raw
    .split(/[\r\n,;]+/)
    .map((s) => s.trim())
    .filter(Boolean)
}

const add = useMutation({
  mutationFn: async () => {
    const parsed = parseEndpointLines(endpointsText.value)
    if (!parsed.length) throw new Error('Enter at least one host:port address.')
    const dpRaw = defaultPortText.value.trim()
    let defaultPort: number | undefined
    if (dpRaw) {
      const n = Number(dpRaw)
      if (!Number.isInteger(n) || n < 1 || n > 65535) {
        throw new Error('Default port must be a whole number from 1 to 65535.')
      }
      defaultPort = n
    }
    return addNetworkEntries(parsed, defaultPort)
  },
  onSuccess: async (updated) => {
    queryClient.setQueryData(keys.network.all(), updated)
    endpointsText.value = ''
    toast.success('Network addresses updated.')
    await queryClient.invalidateQueries({ queryKey: keys.network.root() })
  },
})

// Asking first: nothing is removed until the question is answered. Whatever the answer from the server, the list is read again, so a
// row another admin already removed goes too (the server's refusal is shown above it). The row that was pressed is gone by then, so
// focus goes to the list's region (as the Jobs page does after a delete). While a removal is under way no Remove can be pressed.
const region = useTemplateRef<HTMLElement>('region')
const removing = ref<NetworkEntry | null>(null)
const remove = useMutation({
  mutationFn: removeNetworkEntry,
  onSettled: async () => {
    await queryClient.invalidateQueries({ queryKey: keys.network.root() })
    await nextTick()
    region.value?.focus()
  },
})
function confirmRemove() {
  const entry = removing.value
  if (!entry) return
  removing.value = null
  remove.mutate(entry.id)
}

const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
const address = (e: NetworkEntry) => `${e.host}:${e.port}`
/** Shown beneath address: "Public (non-HTTPS port)" for external unpinned endpoints, pinned IPs when the host is a LAN name. */
const pinned = (e: NetworkEntry) => {
  if (e.addresses.length === 0) return 'Public (non-HTTPS port)'
  return e.addresses.includes(e.host) ? null : e.addresses.join(', ')
}

const addError = computed(() => {
  if (!add.error.value) return null
  if (add.error.value instanceof ApiError) return add.error.value.message
  return add.error.value instanceof Error ? add.error.value.message : 'Those addresses could not be allowed.'
})

const error = computed(() => {
  if (remove.error.value) return 'It could not be removed.'
  if (list.error.value) return list.error.value instanceof ApiError ? list.error.value.message : 'It could not be loaded.'
  return null
})
</script>

<template>
  <AdminPage title="Network" description="Local network addresses and external non-HTTPS ports (SSH, databases) that Meshstead and workspaces may reach. Admins can add them here or approve agent proposals in chat.">
    <Card data-network-add-card>
      <CardHeader>
        <CardTitle class="text-base">Allow addresses</CardTitle>
        <CardDescription>
          Enter one or more <code class="font-mono text-xs">host:port</code> entries (one per line or comma-separated), such as <code class="font-mono text-xs">10.0.0.12:22</code> or <code class="font-mono text-xs">db.example.com:5432</code>.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <form class="flex flex-col gap-3" @submit.prevent="add.mutate()">
          <p v-if="addError" data-add-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive">{{ addError }}</p>
          <div class="grid gap-3 sm:grid-cols-[1fr_10rem]">
            <div class="flex flex-col gap-1.5">
              <Label for="network-endpoints">Addresses</Label>
              <Textarea
                id="network-endpoints"
                v-model="endpointsText"
                data-network-endpoints
                rows="2"
                placeholder="10.0.0.12:22&#10;db.example.com:5432"
                class="font-mono text-sm"
                :disabled="add.isPending.value"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label for="network-default-port">Default port (optional)</Label>
              <Input
                id="network-default-port"
                v-model="defaultPortText"
                data-network-default-port
                inputmode="numeric"
                placeholder="22"
                class="font-mono"
                :disabled="add.isPending.value"
              />
            </div>
          </div>
          <div>
            <Button type="submit" data-network-add :disabled="add.isPending.value || !endpointsText.trim()">
              {{ add.isPending.value ? 'Allowing…' : 'Allow addresses' }}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>

    <!-- Outside the chain below, so a message can never hide the table or the empty state next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>
    <div ref="region" data-network-region tabindex="-1" class="flex flex-col gap-4 outline-none">
    <div v-if="list.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading the network">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>
    <Empty v-else-if="rows && !rows.length" class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Network class="size-5" /></EmptyMedia>
        <EmptyTitle data-empty class="font-serif text-lg font-semibold text-foreground">None yet.</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">Connecting something on your network adds its address here.</EmptyDescription>
      </EmptyHeader>
    </Empty>
    <!-- Wide tables scroll sideways inside the card on a phone, rather than squeezing. -->
    <div v-else-if="rows" class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Addresses on the network">
      <table class="w-full min-w-[30rem] border-collapse text-sm">
        <thead>
          <tr class="border-b bg-muted/60 text-left text-muted-foreground">
            <th scope="col" class="px-4 py-2.5 font-semibold">Address</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Allowed by</th>
            <th scope="col" class="px-4 py-2.5 font-semibold">Since</th>
            <th scope="col" class="px-4 py-2.5 text-right font-semibold">Remove</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in rows" :key="row.id" :data-entry="row.id" class="border-b transition-colors hover:bg-muted/40">
            <td class="px-4 py-2.5 whitespace-nowrap">
              <span data-address class="font-mono font-semibold">{{ address(row) }}</span>
              <span v-if="pinned(row)" data-pinned class="block font-mono text-xs text-muted-foreground">{{ pinned(row) }}</span>
            </td>
            <td class="px-4 py-2.5 whitespace-nowrap">{{ row.allowedByName }}</td>
            <td class="px-4 py-2.5 whitespace-nowrap">{{ date(row.allowedAt) }}</td>
            <td class="px-4 py-2.5 text-right">
              <Button variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" :aria-label="`Remove ${address(row)}`" :disabled="remove.isPending.value" data-remove @click="removing = row">Remove</Button>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
    </div>

    <Dialog :open="removing !== null" @update:open="(open) => { if (!open) removing = null }">
      <DialogContent class="sm:max-w-md" :show-close-button="false">
        <DialogHeader>
          <DialogTitle class="break-words">Remove {{ removing ? address(removing) : '' }}?</DialogTitle>
          <DialogDescription>Connections that use it stop working until an admin connects them again.</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" @click="removing = null">Cancel</Button>
          <Button type="button" data-confirm-remove variant="destructive" @click="confirmRemove">Remove</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
