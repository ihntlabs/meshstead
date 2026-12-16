<script setup lang="ts">
import { Network, Pencil, Plus, X } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, nextTick, ref, shallowRef, useId, useTemplateRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { listSecrets } from '@/features/settings/secretsApi'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { Textarea } from '@/shared/ui/textarea'
import { addNetworkEntries, listNetwork, type NetworkEntry, removeNetworkEntry, updateNetworkEntry } from '../api'
import AdminPage from '../components/AdminPage.vue'

const idPrefix = useId()
const queryClient = useQueryClient()
const NO_SSH_KEY = '__none__'

const list = useQuery({ queryKey: keys.network.all(), queryFn: listNetwork })
const rows = computed(() => list.data.value)
const secretsQuery = useQuery({ queryKey: keys.secrets.mine(), queryFn: listSecrets, retry: false })
const sshKeySuggestions = computed(() =>
  (secretsQuery.data.value?.secrets ?? []).filter((s) => s.kind === 'ssh_key').map((s) => ({ name: s.name, username: s.username })),
)

const addPanelManual = shallowRef<boolean | null>(null)
const addPanelOpen = computed(() => (addPanelManual.value !== null ? addPanelManual.value : Boolean(rows.value && rows.value.length === 0)))
const toggleAddPanel = () => { addPanelManual.value = !addPanelOpen.value }

const endpointsText = ref('')
const defaultPortText = ref('')
const aliasText = ref('')
const sshUserText = ref('')
const sshKeyText = ref(NO_SSH_KEY)
const notesText = ref('')
const allowSelfHost = ref(false)

const parseEndpointLines = (raw: string) => raw.split(/[\r\n,;]+/).map((s) => s.trim()).filter(Boolean)
const isSshPortDetected = computed(() =>
  defaultPortText.value.trim() === '22' || parseEndpointLines(endpointsText.value).some((line) => /:22$/.test(line)),
)
const sshOptionsManual = shallowRef<boolean | null>(null)
const sshOptionsExpanded = computed(() => sshOptionsManual.value ?? isSshPortDetected.value)
watch(isSshPortDetected, (detected) => { if (detected) sshOptionsManual.value = null })
function onSshDetailsToggle(e: Event) {
  const isOpen = (e.target as HTMLDetailsElement).open
  if (isOpen !== sshOptionsExpanded.value) sshOptionsManual.value = isOpen
}

const add = useMutation({
  mutationFn: async () => {
    const parsed = parseEndpointLines(endpointsText.value)
    if (!parsed.length) throw new Error('Enter at least one host:port address.')
    const dpRaw = defaultPortText.value.trim()
    let defaultPort: number | undefined
    if (dpRaw) {
      const n = Number(dpRaw)
      if (!Number.isInteger(n) || n < 1 || n > 65535) throw new Error('Default port must be a whole number from 1 to 65535.')
      defaultPort = n
    }
    return addNetworkEntries(parsed, defaultPort, {
      alias: aliasText.value.trim() || undefined,
      sshUser: sshUserText.value.trim() || undefined,
      sshKey: sshKeyText.value === NO_SSH_KEY ? undefined : sshKeyText.value,
      notes: notesText.value.trim() || undefined,
      allowSelfHost: allowSelfHost.value,
    })
  },
  onSuccess: async (updated) => {
    queryClient.setQueryData(keys.network.all(), updated)
    endpointsText.value = ''
    defaultPortText.value = ''
    aliasText.value = ''
    sshUserText.value = ''
    sshKeyText.value = NO_SSH_KEY
    notesText.value = ''
    allowSelfHost.value = false
    sshOptionsManual.value = null
    addPanelManual.value = false
    toast.success('Network addresses updated.')
    await queryClient.invalidateQueries({ queryKey: keys.network.root() })
  },
})

const editing = ref<NetworkEntry | null>(null)
const editAlias = ref('')
const editSshUser = ref('')
const editSshKey = ref(NO_SSH_KEY)
const editNotes = ref('')
const editReResolve = ref(false)
const editSshKeyOptions = computed(() => {
  const base = [...sshKeySuggestions.value]
  if (editSshKey.value !== NO_SSH_KEY && !base.some((k) => k.name === editSshKey.value)) base.unshift({ name: editSshKey.value, username: null })
  return base
})
function openEdit(entry: NetworkEntry) {
  editing.value = entry
  editAlias.value = entry.alias ?? ''
  editSshUser.value = entry.sshUser ?? ''
  editSshKey.value = entry.sshKey ?? NO_SSH_KEY
  editNotes.value = entry.notes ?? ''
  editReResolve.value = false
}
const saveEdit = useMutation({
  mutationFn: async () => {
    if (!editing.value) return
    return updateNetworkEntry(editing.value.id, {
      alias: editAlias.value.trim() || null,
      sshUser: editSshUser.value.trim() || null,
      sshKey: editSshKey.value === NO_SSH_KEY ? null : editSshKey.value,
      notes: editNotes.value.trim() || null,
      reResolve: editReResolve.value,
    })
  },
  onSuccess: async () => {
    editing.value = null
    toast.success('Host settings updated.')
    await queryClient.invalidateQueries({ queryKey: keys.network.root() })
  },
})

const region = useTemplateRef<HTMLElement>('region')
const removing = ref<NetworkEntry | null>(null)
const remove = useMutation({
  mutationFn: removeNetworkEntry,
  onSettled: async () => {
    removing.value = null
    await queryClient.invalidateQueries({ queryKey: keys.network.root() })
    await nextTick()
    region.value?.focus()
  },
})
const removeDialogOpen = computed({
  get: () => removing.value !== null,
  set: (value: boolean) => { if (!value && !remove.isPending.value) removing.value = null },
})
function confirmRemove() {
  if (removing.value && !remove.isPending.value) remove.mutate(removing.value.id)
}

const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
const address = (e: NetworkEntry) => `${e.host}:${e.port}`
const pinned = (e: NetworkEntry) => (e.addresses.length === 0 ? 'Public (non-HTTPS port)' : e.addresses.includes(e.host) ? null : e.addresses.join(', '))
const addError = computed(() => {
  if (!add.error.value) return null
  if (add.error.value instanceof ApiError) return add.error.value.message
  return add.error.value instanceof Error ? add.error.value.message : 'Those addresses could not be allowed.'
})
const error = computed(() => {
  if (remove.error.value) return 'Could not remove network rule.'
  if (list.error.value) return list.error.value instanceof ApiError ? list.error.value.message : 'Could not load network rules.'
  return null
})
</script>

<template>
  <AdminPage title="Network" description="Local network addresses and non-HTTPS ports (SSH, databases) that Meshstead and workspaces may reach.">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div class="flex items-center gap-2">
        <h2 class="text-base font-semibold text-foreground">Allowed addresses</h2>
        <Badge v-if="rows" variant="secondary">{{ rows.length }}</Badge>
      </div>
      <Button type="button" size="sm" :variant="addPanelOpen ? 'outline' : 'default'" class="pointer-coarse:min-h-11" data-network-add-toggle :aria-expanded="addPanelOpen" @click="toggleAddPanel">
        <X v-if="addPanelOpen" class="size-4" />
        <Plus v-else class="size-4" />
        <span>{{ addPanelOpen ? 'Close' : 'Add rule' }}</span>
      </Button>
    </div>

    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <div ref="region" data-network-region tabindex="-1" class="flex flex-col gap-4 outline-none">
      <div v-if="list.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading the network">
        <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
      </div>
      <Empty v-else-if="rows && !rows.length" class="rounded-2xl border border-solid bg-card py-10 shadow-soft">
        <EmptyHeader>
          <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Network class="size-5" /></EmptyMedia>
          <EmptyTitle data-empty class="font-serif text-lg font-semibold text-foreground">No allowed addresses</EmptyTitle>
          <EmptyDescription class="text-muted-foreground">Approved local network addresses and non-HTTPS ports appear here.</EmptyDescription>
        </EmptyHeader>
      </Empty>
      <div v-else-if="rows" class="overflow-x-auto rounded-2xl border bg-card shadow-soft" tabindex="0" role="region" aria-label="Addresses on the network">
        <table class="w-full min-w-[30rem] border-collapse text-sm">
          <thead>
            <tr class="border-b bg-muted/60 text-left text-muted-foreground">
              <th scope="col" class="px-4 py-2.5 font-semibold">Address</th>
              <th scope="col" class="px-4 py-2.5 font-semibold">Allowed by</th>
              <th scope="col" class="px-4 py-2.5 font-semibold">Since</th>
              <th scope="col" class="px-4 py-2.5 text-right font-semibold">Actions</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="row in rows" :key="row.id" :data-entry="row.id" class="border-b transition-colors hover:bg-muted/40">
              <td class="min-w-0 px-4 py-2.5">
                <div class="flex flex-wrap items-center gap-1.5">
                  <span data-address class="font-mono font-semibold">{{ address(row) }}</span>
                  <Badge v-if="row.alias" variant="secondary" class="font-mono text-xs">{{ row.alias }}</Badge>
                  <Badge v-if="row.sshUser" variant="outline" class="font-mono text-xs">{{ row.sshUser }}</Badge>
                  <Badge v-if="row.sshKey" data-ssh-key-badge variant="outline" class="font-mono text-xs">key: {{ row.sshKey }}</Badge>
                  <Badge v-if="row.allowSelfHost" data-self-host-badge variant="outline" class="text-xs">This server</Badge>
                </div>
                <span v-if="pinned(row)" data-pinned class="block font-mono text-xs text-muted-foreground">{{ pinned(row) }}</span>
                <span v-if="row.notes" class="block text-xs text-muted-foreground">{{ row.notes }}</span>
              </td>
              <td class="whitespace-nowrap px-4 py-2.5">{{ row.allowedByName }}</td>
              <td class="whitespace-nowrap px-4 py-2.5">{{ date(row.allowedAt) }}</td>
              <td class="px-4 py-2.5 text-right">
                <div class="inline-flex items-center gap-2">
                  <Button variant="ghost" size="sm" class="min-h-9 pointer-coarse:min-h-11" :aria-label="`Edit ${address(row)}`" :disabled="remove.isPending.value || saveEdit.isPending.value" data-edit @click="openEdit(row)">
                    <Pencil class="size-3.5" />
                  </Button>
                  <Button variant="outline" size="sm" class="min-h-9 text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11" :aria-label="`Remove ${address(row)}`" :disabled="remove.isPending.value" data-remove @click="removing = row">Remove</Button>
                </div>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>

    <Card v-if="addPanelOpen" data-network-add-card>
      <CardHeader>
        <CardTitle class="text-base">Allow addresses</CardTitle>
        <CardDescription>
          Enter one or more <code class="font-mono text-xs">host:port</code> entries (one per line or comma-separated), such as <code class="font-mono text-xs">10.0.0.12:22</code> or <code class="font-mono text-xs">db.example.com:5432</code>.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <form class="flex flex-col gap-4" @submit.prevent="add.mutate()">
          <p v-if="addError" data-add-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive">{{ addError }}</p>
          <div class="grid items-start gap-4 sm:grid-cols-[minmax(0,1fr)_9.5rem]">
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-endpoints`">Addresses</Label>
              <Textarea :id="`${idPrefix}-endpoints`" v-model="endpointsText" data-network-endpoints rows="2" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="10.0.0.12:22&#10;db.example.com:5432" class="font-mono text-sm" :disabled="add.isPending.value" />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-default-port`">Default port</Label>
              <Input :id="`${idPrefix}-default-port`" v-model="defaultPortText" data-network-default-port inputmode="numeric" placeholder="22" class="font-mono text-sm" :disabled="add.isPending.value" />
            </div>
          </div>

          <details data-network-ssh-options :open="sshOptionsExpanded" class="rounded-xl border border-border/70 bg-muted/20 px-3.5 py-2.5" @toggle="onSshDetailsToggle">
            <summary class="flex cursor-pointer list-none items-center justify-between gap-2 text-xs font-medium text-foreground pointer-coarse:min-h-11">
              <span>SSH host options</span>
              <span class="text-[11px] font-normal text-muted-foreground">{{ isSshPortDetected ? 'Port 22 detected' : 'Alias, user, key & notes' }}</span>
            </summary>
            <div class="mt-3 grid gap-x-4 gap-y-3 border-t border-border/60 pt-3 sm:grid-cols-2">
              <div class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-alias`">SSH alias</Label>
                <Input :id="`${idPrefix}-alias`" v-model="aliasText" data-network-alias autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="pve1 (single host)" class="font-mono text-sm" :disabled="add.isPending.value" />
              </div>
              <div class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-ssh-user`">SSH user</Label>
                <Input :id="`${idPrefix}-ssh-user`" v-model="sshUserText" data-network-ssh-user autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="root" class="font-mono text-sm" :disabled="add.isPending.value" />
              </div>
              <div class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-ssh-key`">Default SSH key</Label>
                <Select v-model="sshKeyText" :disabled="add.isPending.value">
                  <SelectTrigger :id="`${idPrefix}-ssh-key`" data-network-ssh-key class="w-full font-mono text-sm"><SelectValue placeholder="None" class="truncate" /></SelectTrigger>
                  <SelectContent>
                    <SelectItem :value="NO_SSH_KEY">None</SelectItem>
                    <SelectItem v-for="k in sshKeySuggestions" :key="k.name" :value="k.name" class="font-mono text-sm">{{ k.name }}{{ k.username ? ` (${k.username})` : '' }}</SelectItem>
                  </SelectContent>
                </Select>
              </div>
              <div class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-notes`">Notes</Label>
                <Input :id="`${idPrefix}-notes`" v-model="notesText" data-network-notes placeholder="Proxmox hypervisor" class="text-sm" :disabled="add.isPending.value" />
              </div>
            </div>
          </details>

          <div class="flex flex-wrap items-center justify-between gap-3 pt-1">
            <label class="flex cursor-pointer items-center gap-2 text-sm text-muted-foreground">
              <Checkbox v-model="allowSelfHost" data-network-allow-self-host :disabled="add.isPending.value" />
              <span>Allow connections to this server</span>
            </label>
            <Button type="submit" class="pointer-coarse:min-h-11" data-network-add :disabled="add.isPending.value || !endpointsText.trim()">
              {{ add.isPending.value ? 'Allowing…' : 'Allow addresses' }}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>

    <Dialog :open="editing !== null" @update:open="(open) => { if (!open) editing = null }">
      <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md" :show-close-button="false">
        <DialogHeader>
          <DialogTitle class="break-words">Edit {{ editing ? address(editing) : '' }}</DialogTitle>
          <DialogDescription>Update host alias, default SSH user, notes, or re-resolve pinned DNS addresses.</DialogDescription>
        </DialogHeader>
        <form class="flex flex-col gap-3" @submit.prevent="saveEdit.mutate()">
          <p v-if="saveEdit.error.value" role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive">
            {{ saveEdit.error.value instanceof ApiError ? saveEdit.error.value.message : 'Could not update host.' }}
          </p>
          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-edit-alias`">SSH alias</Label>
              <Input :id="`${idPrefix}-edit-alias`" v-model="editAlias" data-edit-alias autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="pve1" class="font-mono text-sm" :disabled="saveEdit.isPending.value" />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-edit-ssh-user`">SSH user</Label>
              <Input :id="`${idPrefix}-edit-ssh-user`" v-model="editSshUser" data-edit-ssh-user autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="root" class="font-mono text-sm" :disabled="saveEdit.isPending.value" />
            </div>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-edit-ssh-key`">Default SSH key</Label>
            <Select v-model="editSshKey" :disabled="saveEdit.isPending.value">
              <SelectTrigger :id="`${idPrefix}-edit-ssh-key`" data-edit-ssh-key class="w-full font-mono text-sm"><SelectValue placeholder="None" class="truncate" /></SelectTrigger>
              <SelectContent>
                <SelectItem :value="NO_SSH_KEY">None</SelectItem>
                <SelectItem v-for="k in editSshKeyOptions" :key="k.name" :value="k.name" class="font-mono text-sm">{{ k.name }}{{ k.username ? ` (${k.username})` : '' }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-edit-notes`">Notes</Label>
            <Input :id="`${idPrefix}-edit-notes`" v-model="editNotes" data-edit-notes placeholder="Proxmox hypervisor" class="text-sm" :disabled="saveEdit.isPending.value" />
          </div>
          <label class="flex cursor-pointer items-center gap-2 text-sm text-muted-foreground">
            <Checkbox v-model="editReResolve" :disabled="saveEdit.isPending.value" />
            <span>Re-resolve DNS and update pinned IP addresses</span>
          </label>
          <DialogFooter class="gap-2">
            <Button type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="saveEdit.isPending.value" @click="editing = null">Cancel</Button>
            <Button type="submit" class="pointer-coarse:min-h-11" data-save-edit :disabled="saveEdit.isPending.value">{{ saveEdit.isPending.value ? 'Saving…' : 'Save' }}</Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>

    <ConfirmDialog
      v-model:open="removeDialogOpen"
      :title="`Remove ${removing ? address(removing) : ''}?`"
      description="Connections to this address will be blocked until allowed again by an admin."
      confirm-label="Remove"
      confirming-label="Removing…"
      variant="destructive"
      :busy="remove.isPending.value"
      confirm-test-id="confirm-remove-network"
      @confirm="confirmRemove"
    />
  </AdminPage>
</template>
