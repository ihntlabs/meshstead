<script setup lang="ts">
import { useMutation, useQueryClient } from '@tanstack/vue-query'
import { shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { setAdminPersonalSshWorkspaces } from '@/shared/api/sshTargetsApi'
import { nouns } from '@/shared/nouns'
import { keys } from '@/shared/query/keys'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription } from '@/shared/ui/field'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  setAdminDirectNodeWorkspaces,
  setAdminExternalNodeAgents,
  setAdminPersonalDevices,
  type OrgSettingsView,
} from '../api'

const props = defineProps<{
  org: OrgSettingsView | undefined
  loading: boolean
}>()

const queryClient = useQueryClient()

const devicesError = shallowRef<string | null>(null)
const allowPersonalDevices = shallowRef(true)
const allowDirectNodeWorkspaces = shallowRef(true)
const allowExternalNodeAgents = shallowRef(true)
const allowSshWorkspaces = shallowRef(true)
const allowPersonalSshWorkspaces = shallowRef(true)

const personalDevicesToggleId = useId()
const personalDevicesDescId = useId()
const directNodeWorkspacesToggleId = useId()
const directNodeWorkspacesDescId = useId()
const externalNodeAgentsToggleId = useId()
const externalNodeAgentsDescId = useId()
const personalSshToggleId = useId()
const personalSshDescId = useId()

watch(
  () => props.org,
  (v) => {
    if (!v) return
    allowPersonalDevices.value = v.allowPersonalDevices ?? true
    allowDirectNodeWorkspaces.value = v.allowDirectNodeWorkspaces ?? true
    allowExternalNodeAgents.value = v.allowExternalNodeAgents ?? true
    allowSshWorkspaces.value = v.allowSshWorkspaces ?? true
    allowPersonalSshWorkspaces.value = v.allowPersonalSshWorkspaces ?? true
  },
  { immediate: true },
)

const personalDevicesMutation = useMutation({
  mutationFn: (nextAllowed: boolean) => setAdminPersonalDevices(nextAllowed),
  onMutate: () => { devicesError.value = null },
  onSuccess: (updated) => {
    allowPersonalDevices.value = updated.allowPersonalDevices
    toast.success(
      updated.allowPersonalDevices
        ? 'Personal companion devices enabled for the organization.'
        : 'Personal companion devices disabled and active connections disconnected.',
    )
    void queryClient.invalidateQueries({ queryKey: keys.adminOrg.root() })
    void queryClient.invalidateQueries({ queryKey: keys.devices.root() })
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : 'Could not update personal devices setting.'
    devicesError.value = message
    toast.error(message)
  },
})

const directNodeWorkspacesMutation = useMutation({
  mutationFn: (nextAllowed: boolean) => setAdminDirectNodeWorkspaces(nextAllowed),
  onMutate: () => { devicesError.value = null },
  onSuccess: (updated) => {
    allowDirectNodeWorkspaces.value = updated.allowDirectNodeWorkspaces
    toast.success(
      updated.allowDirectNodeWorkspaces
        ? 'Direct (unsandboxed) node workspaces enabled.'
        : 'Direct (unsandboxed) node workspaces disabled. Git worktrees stay active.',
    )
    void queryClient.invalidateQueries({ queryKey: keys.adminOrg.root() })
    void queryClient.invalidateQueries({ queryKey: keys.rooms.root() })
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : 'Could not update direct node workspaces setting.'
    devicesError.value = message
    toast.error(message)
  },
})

const externalNodeAgentsMutation = useMutation({
  mutationFn: (nextAllowed: boolean) => setAdminExternalNodeAgents(nextAllowed),
  onMutate: () => { devicesError.value = null },
  onSuccess: (updated) => {
    allowExternalNodeAgents.value = updated.allowExternalNodeAgents
    toast.success(updated.allowExternalNodeAgents ? 'External bridged node agents enabled.' : 'External bridged node agents disabled.')
    void queryClient.invalidateQueries({ queryKey: keys.adminOrg.root() })
    void queryClient.invalidateQueries({ queryKey: keys.agents.root() })
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : 'Could not update external bridged node agents setting.'
    devicesError.value = message
    toast.error(message)
  },
})

const personalSshMutation = useMutation({
  mutationFn: (nextAllowed: boolean) => setAdminPersonalSshWorkspaces(nextAllowed),
  onMutate: () => { devicesError.value = null },
  onSuccess: (updated) => {
    allowPersonalSshWorkspaces.value = updated.allowPersonalSshWorkspaces
    toast.success(
      updated.allowPersonalSshWorkspaces
        ? 'Personal SSH workspaces enabled.'
        : 'Personal SSH workspaces disabled.',
    )
    void queryClient.invalidateQueries({ queryKey: keys.adminOrg.root() })
    void queryClient.invalidateQueries({ queryKey: keys.sshTargets.root() })
    void queryClient.invalidateQueries({ queryKey: keys.rooms.root() })
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : 'Could not update personal SSH workspaces setting.'
    devicesError.value = message
    toast.error(message)
  },
})
</script>

<template>
  <Card data-personal-devices-card>
    <CardHeader>
      <CardTitle>Personal companion devices &amp; remote workspaces</CardTitle>
      <CardDescription>
        Control whether members can pair their own computers with <code class="font-mono text-xs">meshstead-node</code> or add personal SSH targets for private 1-on-1 chats.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <div v-if="loading" class="flex flex-col gap-3" aria-busy="true" aria-label="Loading personal devices setting">
        <Skeleton class="h-14 w-full rounded-xl" />
      </div>
      <div v-else class="space-y-3">
        <p v-if="devicesError" data-personal-devices-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
          {{ devicesError }}
        </p>
        <Field>
          <label class="flex min-h-12 cursor-pointer items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3 pointer-coarse:min-h-11">
            <Checkbox
              :id="personalDevicesToggleId"
              data-allow-personal-devices
              class="mt-0.5"
              :model-value="allowPersonalDevices"
              :disabled="personalDevicesMutation.isPending.value"
              :aria-describedby="personalDevicesDescId"
              @update:model-value="(v) => personalDevicesMutation.mutate(v === true)"
            />
            <span class="font-semibold">Allow personal companion devices</span>
          </label>
          <FieldDescription :id="personalDevicesDescId">
            Enabled by default. Turning this off immediately disconnects all active <code class="font-mono text-xs">/hubs/node</code> connections and blocks new device pairings across your {{ nouns.org }}.
          </FieldDescription>
        </Field>
        <Field>
          <label
            :class="[
              'flex min-h-12 items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3 pointer-coarse:min-h-11',
              allowPersonalDevices ? 'cursor-pointer' : 'cursor-not-allowed opacity-60',
            ]"
          >
            <Checkbox
              :id="directNodeWorkspacesToggleId"
              data-allow-direct-node-workspaces
              class="mt-0.5"
              :model-value="allowDirectNodeWorkspaces"
              :disabled="!allowPersonalDevices || directNodeWorkspacesMutation.isPending.value"
              :aria-describedby="directNodeWorkspacesDescId"
              @update:model-value="(v) => directNodeWorkspacesMutation.mutate(v === true)"
            />
            <span class="font-semibold">Allow direct (unsandboxed) node workspaces</span>
          </label>
          <FieldDescription :id="directNodeWorkspacesDescId">
            Allows members to bind a private chat directly to a live local folder without a Git worktree. Turning this off unbinds active direct-folder rooms while preserving Git worktree bindings.
          </FieldDescription>
        </Field>
        <Field>
          <label :class="['flex min-h-12 items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3 pointer-coarse:min-h-11', allowPersonalDevices ? 'cursor-pointer' : 'cursor-not-allowed opacity-60']">
            <Checkbox
              :id="externalNodeAgentsToggleId"
              data-allow-external-node-agents
              class="mt-0.5"
              :model-value="allowExternalNodeAgents"
              :disabled="!allowPersonalDevices || externalNodeAgentsMutation.isPending.value"
              :aria-describedby="externalNodeAgentsDescId"
              @update:model-value="(v) => externalNodeAgentsMutation.mutate(v === true)"
            />
            <span class="font-semibold">Allow external bridged node agents</span>
          </label>
          <FieldDescription :id="externalNodeAgentsDescId">
            Allows members to bridge local ACP agents (such as Claude Code or Codex) from their workstation into private 1-on-1 chats.
          </FieldDescription>
        </Field>
        <Field>
          <label :class="['flex min-h-12 items-start gap-3.5 rounded-xl border bg-card px-3.5 py-3 pointer-coarse:min-h-11', allowSshWorkspaces ? 'cursor-pointer' : 'cursor-not-allowed opacity-60']">
            <Checkbox
              :id="personalSshToggleId"
              data-allow-personal-ssh-workspaces
              class="mt-0.5"
              :model-value="allowPersonalSshWorkspaces"
              :disabled="!allowSshWorkspaces || personalSshMutation.isPending.value"
              :aria-describedby="personalSshDescId"
              @update:model-value="(v) => personalSshMutation.mutate(v === true)"
            />
            <span class="font-semibold">Allow personal SSH workspaces</span>
          </label>
          <FieldDescription :id="personalSshDescId">
            Allows members to connect their own remote servers over SSH inside private 1-on-1 chats (requiring public hosts or admin-approved network rules).
          </FieldDescription>
        </Field>
        <p class="pt-1 text-xs text-muted-foreground">
          Organization-wide Workspace Host, SSH Server, and LAN Bridge toggles live in
          <RouterLink to="/admin/infrastructure?tab=hosts" class="font-medium text-primary hover:underline">Infrastructure &amp; Safety → Hosts &amp; bridges</RouterLink>.
        </p>
      </div>
    </CardContent>
  </Card>
</template>
