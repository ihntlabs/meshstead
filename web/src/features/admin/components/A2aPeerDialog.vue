<script setup lang="ts">
import { Globe, Loader2, RefreshCw, ShieldAlert } from '@lucide/vue'
import { useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import type { AgentSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import {
  createA2aAgent,
  discoverA2aAgent,
  updateA2aAgent,
  type A2aAuthScheme,
  type A2aDiscoveredCardView,
} from '../a2aAgentsApi'
import AgentGroupsPicker from './AgentGroupsPicker.vue'

const props = defineProps<{
  agent?: AgentSummary | null
}>()

const emit = defineEmits<{
  saved: [id: string]
}>()

const open = defineModel<boolean>('open', { default: false })
const qc = useQueryClient()

const urlId = useId()
const authSchemeId = useId()
const authHeaderId = useId()
const authTokenId = useId()
const clearTokenId = useId()
const internalNetId = useId()
const selfHostId = useId()
const agentIdInputId = useId()
const displayNameId = useId()
const roleId = useId()
const soulId = useId()

const isEdit = computed(() => Boolean(props.agent))

const url = shallowRef('')
const authScheme = shallowRef<A2aAuthScheme>('None')
const authHeaderName = shallowRef('X-API-Key')
const authToken = shallowRef('')
const clearAuthToken = shallowRef(false)
const allowInternalNetwork = shallowRef(false)
const allowSelfHost = shallowRef(false)

const agentId = shallowRef('')
const displayName = shallowRef('')
const role = shallowRef('')
const soul = shallowRef('')
const groupIds = shallowRef<string[]>([])

const discovering = shallowRef(false)
const saving = shallowRef(false)
const error = shallowRef<string | null>(null)
const discovered = shallowRef<A2aDiscoveredCardView | null>(null)

function hydrate() {
  error.value = null
  discovering.value = false
  saving.value = false
  discovered.value = null
  authToken.value = ''
  clearAuthToken.value = false
  const a = props.agent
  if (a?.a2a) {
    url.value = a.a2a.baseUrl
    authScheme.value = a.a2a.authScheme
    authHeaderName.value = a.a2a.authHeaderName || 'X-API-Key'
    allowInternalNetwork.value = a.a2a.allowInternalNetwork
    allowSelfHost.value = a.a2a.allowSelfHost
    agentId.value = a.id
    displayName.value = a.displayName
    role.value = a.role ?? ''
    soul.value = a.soul ?? ''
    groupIds.value = [...(a.groupIds ?? [])]
  } else {
    url.value = ''
    authScheme.value = 'None'
    authHeaderName.value = 'X-API-Key'
    allowInternalNetwork.value = false
    allowSelfHost.value = false
    agentId.value = ''
    displayName.value = ''
    role.value = ''
    soul.value = ''
    groupIds.value = []
  }
}

watch(open, (isOpen) => {
  if (isOpen) hydrate()
})

const slugifyId = (name: string) =>
  name
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .slice(0, 32)

const headerInvalid = computed(() => authScheme.value === 'ApiKey' && !authHeaderName.value.trim())

const canDiscover = computed(() => Boolean(url.value.trim()) && !headerInvalid.value && !discovering.value && !saving.value)

const canSave = computed(() => {
  if (saving.value || discovering.value || !url.value.trim() || headerInvalid.value) return false
  if (isEdit.value) return Boolean(displayName.value.trim())
  return /^[a-z][a-z0-9-]{1,31}$/.test(agentId.value.trim())
})

const previewSkills = computed(() => discovered.value?.skills ?? props.agent?.a2a?.skills ?? [])

async function handleDiscover() {
  if (!canDiscover.value) return
  error.value = null
  discovering.value = true
  try {
    const card = await discoverA2aAgent({
      url: url.value.trim(),
      allowInternalNetwork: allowInternalNetwork.value,
      allowSelfHost: allowSelfHost.value,
      authScheme: authScheme.value,
      authHeaderName: authScheme.value === 'ApiKey' ? authHeaderName.value.trim() : null,
      authToken: authScheme.value !== 'None' && authToken.value.trim() ? authToken.value.trim() : null,
    })
    discovered.value = card
    if (!displayName.value.trim() && card.name) displayName.value = card.name
    if (!isEdit.value && !agentId.value.trim() && card.name) {
      const slug = slugifyId(card.name)
      if (/^[a-z]/.test(slug)) agentId.value = slug
    }
    if (!role.value.trim() && card.description) role.value = card.description.slice(0, 160)
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'Could not discover A2A Agent Card.'
  } finally {
    discovering.value = false
  }
}

async function handleSave() {
  if (!canSave.value) return
  error.value = null
  saving.value = true
  const common = {
    url: url.value.trim(),
    allowInternalNetwork: allowInternalNetwork.value,
    allowSelfHost: allowSelfHost.value,
    authScheme: authScheme.value,
    authHeaderName: authScheme.value === 'ApiKey' ? authHeaderName.value.trim() : null,
    authToken: authScheme.value !== 'None' && authToken.value.trim() ? authToken.value.trim() : null,
    groupIds: groupIds.value,
    soul: soul.value.trim() || null,
    role: role.value.trim() || null,
  }
  try {
    let savedId = agentId.value.trim()
    if (isEdit.value && props.agent) {
      savedId = props.agent.id
      await updateA2aAgent(savedId, {
        ...common,
        displayName: displayName.value.trim(),
        clearAuthToken: clearAuthToken.value || authScheme.value === 'None',
      })
      toast.success('A2A peer updated.')
    } else {
      const created = await createA2aAgent({
        id: savedId,
        displayName: displayName.value.trim() || null,
        ...common,
      })
      savedId = created?.id || savedId
      toast.success('A2A peer added.')
    }
    void qc.invalidateQueries({ queryKey: keys.agents.root() })
    open.value = false
    emit('saved', savedId)
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'Could not save A2A peer.'
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-xl" data-a2a-peer-dialog>
      <DialogHeader>
        <DialogTitle class="flex items-center gap-2">
          <Globe class="size-4 text-primary" aria-hidden="true" />
          {{ isEdit ? `Edit A2A peer · ${agent?.displayName}` : 'Add A2A peer' }}
        </DialogTitle>
        <DialogDescription>
          Connect an external HTTP Agent-to-Agent (A2A v1.0) server by discovering its Agent Card. Outbound turns send only prompt text — never Meshstead tools or vault secrets.
        </DialogDescription>
      </DialogHeader>

      <p v-if="error" data-a2a-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-medium text-destructive">
        {{ error }}
      </p>

      <form class="space-y-4" @submit.prevent="handleSave">
        <div class="space-y-3">
          <div class="space-y-1.5">
            <Label :for="urlId">Agent base URL</Label>
            <div class="flex flex-col gap-2 sm:flex-row">
              <Input
                :id="urlId"
                v-model="url"
                data-a2a-url
                type="url"
                placeholder="https://peer.example.com"
                autocorrect="off"
                autocapitalize="off"
                spellcheck="false"
                class="flex-1"
                required
              />
              <Button type="button" variant="outline" data-a2a-discover-btn class="shrink-0 pointer-coarse:min-h-11" :disabled="!canDiscover" @click="handleDiscover">
                <Loader2 v-if="discovering" class="size-4 animate-spin" aria-hidden="true" />
                <RefreshCw v-else class="size-4" aria-hidden="true" />
                Discover Agent Card
              </Button>
            </div>
          </div>

          <div class="grid gap-3 sm:grid-cols-2">
            <div class="space-y-1.5">
              <Label :for="authSchemeId">Authentication</Label>
              <Select :model-value="authScheme" @update:model-value="(v) => { authScheme = v as A2aAuthScheme }">
                <SelectTrigger :id="authSchemeId" data-a2a-auth-scheme class="w-full pointer-coarse:min-h-11">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="None">None</SelectItem>
                  <SelectItem value="Bearer">Bearer token</SelectItem>
                  <SelectItem value="ApiKey">API key header</SelectItem>
                </SelectContent>
              </Select>
            </div>
            <div v-if="authScheme === 'ApiKey'" class="space-y-1.5">
              <Label :for="authHeaderId">Auth header name</Label>
              <Input :id="authHeaderId" v-model="authHeaderName" data-a2a-auth-header placeholder="X-API-Key" autocorrect="off" autocapitalize="off" spellcheck="false" />
            </div>
            <div v-if="authScheme !== 'None'" :class="['space-y-1.5', authScheme === 'ApiKey' ? 'sm:col-span-2' : '']">
              <Label :for="authTokenId">{{ authScheme === 'Bearer' ? 'Bearer token' : 'API key' }}</Label>
              <SecretInput
                :id="authTokenId"
                v-model="authToken"
                data-a2a-auth-token
                autocomplete="new-password"
                :placeholder="isEdit && agent?.a2a?.hasAuthToken ? 'Leave blank to keep saved token' : 'Paste token'"
                :disabled="clearAuthToken"
              />
            </div>
          </div>

          <label v-if="isEdit && agent?.a2a?.hasAuthToken && authScheme !== 'None'" :for="clearTokenId" class="flex cursor-pointer items-center gap-2 text-xs text-muted-foreground pointer-coarse:min-h-11">
            <Checkbox :id="clearTokenId" v-model="clearAuthToken" data-a2a-clear-token />
            <span>Clear saved authentication token</span>
          </label>

          <details class="rounded-lg border border-border/80 bg-muted/20 px-3 py-2">
            <summary class="cursor-pointer select-none text-xs font-medium text-foreground pointer-coarse:min-h-11 pointer-coarse:content-center">
              Network options
            </summary>
            <div class="mt-2.5 space-y-2 border-t border-border/60 pt-2.5">
              <label :for="internalNetId" class="flex cursor-pointer items-start gap-2.5 text-xs pointer-coarse:min-h-11">
                <Checkbox :id="internalNetId" v-model="allowInternalNetwork" data-a2a-allow-internal class="mt-0.5" />
                <span><strong class="text-foreground">Allow internal network</strong> — permit private/LAN hosts pinned to discovered IPs.</span>
              </label>
              <label :for="selfHostId" class="flex cursor-pointer items-start gap-2.5 text-xs pointer-coarse:min-h-11">
                <Checkbox :id="selfHostId" v-model="allowSelfHost" data-a2a-allow-self-host class="mt-0.5" />
                <span><strong class="text-foreground">Allow self-host address</strong> — permit connecting to this server's own LAN IP.</span>
              </label>
            </div>
          </details>
        </div>

        <!-- Discovered Agent Card Preview -->
        <div v-if="discovered" data-a2a-card-preview class="space-y-2 rounded-xl border border-primary/30 bg-primary/5 p-3">
          <div class="flex flex-wrap items-center gap-1.5">
            <span class="text-sm font-semibold text-foreground">{{ discovered.name }}</span>
            <Badge v-if="discovered.protocolVersion" variant="outline" class="font-mono text-[0.6875rem]">v{{ discovered.protocolVersion }}</Badge>
            <Badge variant="secondary" class="text-[0.6875rem]">{{ discovered.streamingSupported ? 'Streaming' : 'Standard' }}</Badge>
            <Badge v-if="discovered.isInternalHost" variant="outline" class="border-status-warning/40 text-[0.6875rem] text-status-warning">Internal host</Badge>
          </div>
          <p v-if="discovered.description" class="text-xs text-muted-foreground">{{ discovered.description }}</p>
          <p v-if="discovered.isInternalHost && discovered.resolvedAddresses.length" class="flex items-center gap-1.5 font-mono text-[0.6875rem] text-status-warning">
            <ShieldAlert class="size-3.5 shrink-0" aria-hidden="true" />
            Pinned IPs: {{ discovered.resolvedAddresses.join(', ') }}
          </p>
          <div v-if="previewSkills.length" class="flex flex-wrap gap-1.5 pt-0.5" data-a2a-skills-list>
            <Badge v-for="s in previewSkills" :key="s.id" variant="outline" :data-a2a-skill="s.id" class="text-[0.6875rem] font-normal">
              {{ s.name }}
            </Badge>
          </div>
        </div>

        <div class="grid gap-3 border-t border-border/60 pt-3 sm:grid-cols-2">
          <div class="space-y-1.5">
            <Label :for="agentIdInputId">Agent ID</Label>
            <Input :id="agentIdInputId" v-model="agentId" data-a2a-id :disabled="isEdit" pattern="[a-z][a-z0-9\-]{1,31}" placeholder="research-peer" autocorrect="off" autocapitalize="off" spellcheck="false" required />
          </div>
          <div class="space-y-1.5">
            <Label :for="displayNameId">Display name</Label>
            <Input :id="displayNameId" v-model="displayName" data-a2a-display-name placeholder="Research Peer" maxlength="100" :required="isEdit" />
          </div>
          <div class="space-y-1.5 sm:col-span-2">
            <Label :for="roleId">Role (optional)</Label>
            <Input :id="roleId" v-model="role" data-a2a-role maxlength="160" />
          </div>
          <div class="space-y-1.5 sm:col-span-2">
            <Label :for="soulId">Persona / notes (optional)</Label>
            <Textarea :id="soulId" v-model="soul" data-a2a-soul class="min-h-16 text-sm" />
          </div>
        </div>

        <AgentGroupsPicker :key="agent?.id || 'new-a2a'" v-model="groupIds" />

        <DialogFooter>
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="saving" @click="open = false">Cancel</Button>
          <Button type="submit" data-a2a-save-btn class="pointer-coarse:min-h-11" :disabled="!canSave">
            <Loader2 v-if="saving" class="size-4 animate-spin" aria-hidden="true" />
            {{ saving ? 'Saving…' : isEdit ? 'Save A2A peer' : 'Create A2A peer' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
