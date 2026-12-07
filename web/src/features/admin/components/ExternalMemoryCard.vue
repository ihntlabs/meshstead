<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { ChevronDownIcon, ChevronRightIcon, CopyIcon, PlusIcon, Trash2Icon } from '@lucide/vue'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  deleteExternalMemoryProvider,
  getExternalMemoryBanks,
  getExternalMemoryProvider,
  listAgents,
  listPeople,
  listSharedRooms,
  saveExternalMemoryProvider,
  testExternalMemoryProvider,
  type ExternalMemoryBankMapping,
  type ExternalMemoryMode,
  type ExternalMemoryProviderKind,
  type ExternalMemoryTestView,
} from '../api'
import { listGroups } from '../groupsApi'
import { listMcpServers, type McpServerView } from '../integrationsApi'

const queryClient = useQueryClient()

const setting = useQuery({
  queryKey: keys.externalMemory.setting(),
  queryFn: getExternalMemoryProvider,
})
const view = computed(() => setting.data.value)

const providerKind = ref<ExternalMemoryProviderKind>('None')
const baseUrl = ref('')
const bankPrefix = ref('')
const apiKey = ref('')
const mode = ref<ExternalMemoryMode>('Augment')
const timeoutSeconds = ref('3')
const isolatePrivateByAgent = ref(false)
const bankMappings = ref<ExternalMemoryBankMapping[]>([])
const mcpServerSlug = ref('')
const mcpRecallTool = ref('')
const mcpRecallQueryArg = ref('query')
const mcpRetainTool = ref('__none__')
const mcpRetainTextArg = ref('content')
const mcpScopeArg = ref('')

const isConfigured = computed(() => providerKind.value !== 'None')
const isMcp = computed(() => providerKind.value === 'Mcp')

const mcpServersQuery = useQuery({
  queryKey: keys.mcp.all(),
  queryFn: listMcpServers,
  enabled: isMcp,
})
const mcpServers = computed<McpServerView[]>(() => mcpServersQuery.data.value ?? [])
const selectedMcpServer = computed(() =>
  mcpServers.value.find((s) => s.slug === mcpServerSlug.value) ?? null,
)
const mcpTools = computed(() => selectedMcpServer.value?.tools ?? [])

const peopleQuery = useQuery({
  queryKey: keys.people.all(),
  queryFn: listPeople,
  enabled: isConfigured,
})
const roomsQuery = useQuery({
  queryKey: keys.rooms.all(),
  queryFn: listSharedRooms,
  enabled: isConfigured,
})
const agentsQuery = useQuery({
  queryKey: keys.agents.all(),
  queryFn: listAgents,
  enabled: isConfigured,
})
const banksQuery = useQuery({
  queryKey: keys.externalMemory.banks(),
  queryFn: getExternalMemoryBanks,
  enabled: isConfigured,
})
const groupsQuery = useQuery({
  queryKey: keys.groups.all(),
  queryFn: listGroups,
  enabled: isConfigured,
})

const people = computed(() => peopleQuery.data.value ?? [])
const rooms = computed(() => roomsQuery.data.value ?? [])
const groups = computed(() => groupsQuery.data.value ?? [])
const agents = computed(() => agentsQuery.data.value ?? [])
const computedBanks = computed(() => banksQuery.data.value?.computedBanks ?? [])

const newTargetKind = ref<'private' | 'room' | 'org' | 'group'>('private')
const newTargetId = ref('')
const newAgentId = ref('__all__')
const newBankId = ref('')
const newReadOnly = ref(true)
const newExcludePrivateWrites = ref(false)
const showComputedBanks = ref(false)
const copiedBankId = ref<string | null>(null)

const availableTargets = computed(() => {
  if (newTargetKind.value === 'private')
    return people.value.map((p) => ({ id: p.id, name: p.displayName }))
  if (newTargetKind.value === 'room')
    return rooms.value.map((r) => ({ id: r.id, name: r.name }))
  if (newTargetKind.value === 'group')
    return groups.value.map((g) => ({ id: g.id, name: g.name }))
  const orgId = view.value?.orgId ?? ''
  return orgId ? [{ id: orgId, name: 'Entire organization' }] : []
})

watch(
  [newTargetKind, availableTargets],
  ([, targets]) => {
    if (!targets.some((t) => t.id === newTargetId.value)) {
      newTargetId.value = targets[0]?.id ?? ''
    }
  },
  { immediate: true },
)

function follow() {
  const v = view.value
  if (!v) return
  providerKind.value = v.providerKind
  baseUrl.value = v.baseUrl ?? ''
  bankPrefix.value = v.bankPrefix ?? ''
  apiKey.value = ''
  mode.value = v.mode
  timeoutSeconds.value = String(v.timeoutSeconds ?? 3)
  isolatePrivateByAgent.value = v.isolatePrivateByAgent ?? false
  bankMappings.value = (v.bankMappings ?? []).map((m) => ({ ...m }))
  mcpServerSlug.value = v.mcpServerSlug ?? ''
  mcpRecallTool.value = v.mcpRecallTool ?? ''
  mcpRecallQueryArg.value = v.mcpRecallQueryArg ?? 'query'
  mcpRetainTool.value = v.mcpRetainTool || '__none__'
  mcpRetainTextArg.value = v.mcpRetainTextArg ?? 'content'
  mcpScopeArg.value = v.mcpScopeArg ?? ''
}

function onSelectMcpServer(slug: string) {
  mcpServerSlug.value = slug
  clearFeedback()
  const server = mcpServers.value.find((s) => s.slug === slug)
  if (!server) return
  const firstRead = server.tools.find((t) => t.effect === 'Read' || /recall|search|query|get|list/i.test(t.remoteName))
  if (firstRead) onSelectRecallTool(firstRead.remoteName)
  else mcpRecallTool.value = server.tools[0]?.remoteName ?? ''
  const firstWrite = server.tools.find((t) => t.effect === 'Write' && /retain|save|add|store|remember|create/i.test(t.remoteName))
  if (firstWrite) onSelectRetainTool(firstWrite.remoteName)
  else mcpRetainTool.value = '__none__'
}

function onSelectRecallTool(toolName: string) {
  mcpRecallTool.value = toolName
  clearFeedback()
  if (!mcpRecallQueryArg.value) mcpRecallQueryArg.value = 'query'
}

function onSelectRetainTool(toolName: string) {
  mcpRetainTool.value = toolName
  clearFeedback()
  if (toolName === '__none__') return
  if (!mcpRetainTextArg.value) mcpRetainTextArg.value = 'content'
}

let followed = false
watch(
  view,
  (v) => {
    if (!v || followed) return
    followed = true
    follow()
  },
  { immediate: true },
)

const keyPlaceholder = computed(() =>
  view.value?.apiKeySet ? (view.value.apiKeyLast4 ? `•••• ${view.value.apiKeyLast4}` : '••••') : '',
)

const refusal = ref<string | null>(null)
const testResult = ref<ExternalMemoryTestView | null>(null)

function clearFeedback() {
  refusal.value = null
  testResult.value = null
}

function targetName(mapping: ExternalMemoryBankMapping): string {
  if (mapping.targetKind === 'private') {
    return people.value.find((p) => p.id === mapping.targetId)?.displayName ?? mapping.targetId
  }
  if (mapping.targetKind === 'room') {
    return rooms.value.find((r) => r.id === mapping.targetId)?.name ?? mapping.targetId
  }
  if (mapping.targetKind === 'group') {
    return groups.value.find((g) => g.id === mapping.targetId)?.name ?? mapping.targetId
  }
  return 'Entire organization'
}

function targetKindLabel(kind: ExternalMemoryBankMapping['targetKind']): string {
  if (kind === 'private') return 'Private'
  if (kind === 'room') return 'Room'
  if (kind === 'group') return 'Group'
  return 'Org'
}

function agentName(agentId: string | null): string {
  if (!agentId) return 'All agents'
  return agents.value.find((a) => a.id === agentId)?.displayName ?? agentId
}

function addMapping() {
  clearFeedback()
  const bankId = newBankId.value.trim()
  if (!newTargetId.value || !bankId) return
  bankMappings.value = [
    ...bankMappings.value,
    {
      id: `draft-${Date.now()}-${Math.random().toString(36).slice(2, 7)}`,
      targetKind: newTargetKind.value,
      targetId: newTargetId.value,
      agentId: newAgentId.value === '__all__' ? null : newAgentId.value,
      bankId,
      readOnly: newReadOnly.value,
      excludePrivateWrites: !newReadOnly.value && newExcludePrivateWrites.value,
    },
  ]
  newBankId.value = ''
  newReadOnly.value = true
  newExcludePrivateWrites.value = false
}

function removeMapping(id: string) {
  clearFeedback()
  bankMappings.value = bankMappings.value.filter((m) => m.id !== id)
}

async function copyBankId(bankId: string) {
  try {
    await navigator.clipboard.writeText(bankId)
    copiedBankId.value = bankId
    toast.success('Bank ID copied.')
    setTimeout(() => {
      if (copiedBankId.value === bankId) copiedBankId.value = null
    }, 1500)
  } catch {
    toast.error('Could not copy bank ID.')
  }
}

const save = useMutation({
  mutationFn: (kind: ExternalMemoryProviderKind) =>
    saveExternalMemoryProvider({
      providerKind: kind,
      baseUrl: kind === 'Hindsight' ? baseUrl.value.trim() || null : null,
      bankPrefix: kind === 'None' ? null : bankPrefix.value.trim() || null,
      apiKey: kind === 'Hindsight' ? apiKey.value.trim() || null : null,
      mode: mode.value,
      timeoutSeconds: Number.parseInt(timeoutSeconds.value, 10) || 3,
      isolatePrivateByAgent: kind === 'None' ? false : isolatePrivateByAgent.value,
      bankMappings:
        kind === 'None'
          ? []
          : bankMappings.value.map((m) => ({
              ...m,
              id: m.id.startsWith('draft-') ? '' : m.id,
            })),
      mcpServerSlug: kind === 'Mcp' ? mcpServerSlug.value.trim() || null : null,
      mcpRecallTool: kind === 'Mcp' ? mcpRecallTool.value.trim() || null : null,
      mcpRecallQueryArg: kind === 'Mcp' ? mcpRecallQueryArg.value.trim() || null : null,
      mcpRetainTool: kind === 'Mcp' && mcpRetainTool.value !== '__none__' ? mcpRetainTool.value.trim() || null : null,
      mcpRetainTextArg: kind === 'Mcp' ? mcpRetainTextArg.value.trim() || null : null,
      mcpScopeArg: kind === 'Mcp' ? mcpScopeArg.value.trim() || null : null,
    }),
  onMutate: clearFeedback,
  onSuccess: async (_result, kind) => {
    toast.success(kind === 'None' ? 'External memory turned off.' : 'External memory provider saved.')
    await queryClient.refetchQueries({ queryKey: keys.externalMemory.root() })
    follow()
  },
  onError: (e) => {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e.message)
  },
})

const remove = useMutation({
  mutationFn: () => deleteExternalMemoryProvider(),
  onMutate: clearFeedback,
  onSuccess: async () => {
    toast.success('External memory provider removed.')
    await queryClient.refetchQueries({ queryKey: keys.externalMemory.root() })
    follow()
  },
  onError: (e) => {
    toast.error(e.message)
  },
})

const testConn = useMutation({
  mutationFn: () =>
    testExternalMemoryProvider({
      providerKind: providerKind.value,
      baseUrl: providerKind.value === 'Hindsight' ? baseUrl.value.trim() || null : null,
      bankPrefix: bankPrefix.value.trim() || null,
      apiKey: providerKind.value === 'Hindsight' ? apiKey.value.trim() || null : null,
      timeoutSeconds: Number.parseInt(timeoutSeconds.value, 10) || 3,
      mcpServerSlug: providerKind.value === 'Mcp' ? mcpServerSlug.value.trim() || null : null,
      mcpRecallTool: providerKind.value === 'Mcp' ? mcpRecallTool.value.trim() || null : null,
      mcpRetainTool:
        providerKind.value === 'Mcp' && mcpRetainTool.value !== '__none__' ? mcpRetainTool.value.trim() || null : null,
    }),
  onMutate: () => {
    clearFeedback()
  },
  onSuccess: (res) => {
    testResult.value = res
  },
  onError: (e) => {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e.message)
  },
})

const busy = computed(() => save.isPending.value || remove.isPending.value)
const testing = computed(() => testConn.isPending.value)
const loadError = computed(() =>
  setting.error.value
    ? setting.error.value instanceof ApiError
      ? setting.error.value.message
      : 'External memory settings could not be loaded.'
    : null,
)

function submit() {
  if (busy.value) return
  save.mutate(providerKind.value)
}
</script>

<template>
  <Card>
    <CardHeader>
      <CardTitle>External memory provider</CardTitle>
      <CardDescription>
        Meshstead includes built-in Postgres/pgvector memory by default. Optionally connect Hindsight natively or bind any MCP memory plugin (Mem0, Zep, Qdrant, Supermemory, etc.) for automatic per-turn recall and retain.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <p
        v-if="loadError"
        data-error
        role="alert"
        class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
      >
        {{ loadError }}
      </p>
      <div v-else-if="setting.isPending.value" class="flex flex-col gap-4" aria-busy="true">
        <Skeleton class="h-11 w-full rounded-lg" />
        <Skeleton class="h-11 w-full rounded-lg" />
      </div>
      <form v-else novalidate @submit.prevent="submit">
        <FieldGroup>
          <Field>
            <FieldLabel for="ext-memory-provider">Provider</FieldLabel>
            <Select v-model="providerKind" @update:model-value="clearFeedback">
              <SelectTrigger id="ext-memory-provider" class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem value="None">Off (built-in memory only)</SelectItem>
                  <SelectItem value="Hindsight">Hindsight (native)</SelectItem>
                  <SelectItem value="Mcp">MCP server (plugin hook)</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
            <FieldDescription>
              To let agents call a memory store on demand, install an MCP memory server under
              <router-link to="/settings/integrations?tab=plugins" class="underline hover:text-foreground">Integrations &amp; Credentials → Plugins &amp; MCP</router-link>.
            </FieldDescription>
          </Field>

          <template v-if="providerKind !== 'None'">
            <template v-if="providerKind === 'Hindsight'">
              <Field>
                <FieldLabel for="ext-memory-url">Base URL</FieldLabel>
                <Input
                  id="ext-memory-url"
                  v-model="baseUrl"
                  type="url"
                  placeholder="https://memory.example.com"
                  @input="clearFeedback"
                />
              </Field>

              <Field>
                <FieldLabel for="ext-memory-key">API key</FieldLabel>
                <Input
                  id="ext-memory-key"
                  v-model="apiKey"
                  type="password"
                  autocomplete="off"
                  :placeholder="keyPlaceholder || 'Optional bearer token'"
                  @input="clearFeedback"
                />
                <FieldDescription v-if="view?.apiKeySet">
                  Leave blank to keep the currently saved key.
                </FieldDescription>
              </Field>
            </template>

            <template v-if="providerKind === 'Mcp'">
              <Field>
                <FieldLabel for="ext-memory-mcp-server">MCP server</FieldLabel>
                <p v-if="mcpServers.length === 0" class="text-sm text-muted-foreground">
                  No MCP servers configured yet. Add one under
                  <router-link to="/settings/integrations?tab=plugins" class="underline hover:text-foreground">Integrations &amp; Credentials → Plugins &amp; MCP</router-link>
                  first.
                </p>
                <Select v-else :model-value="mcpServerSlug" @update:model-value="(v) => onSelectMcpServer(String(v))">
                  <SelectTrigger id="ext-memory-mcp-server" class="w-full">
                    <SelectValue placeholder="Choose an MCP server" />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem v-for="s in mcpServers" :key="s.slug" :value="s.slug">
                        {{ s.name }} ({{ s.slug }})
                      </SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
              </Field>

              <div v-if="selectedMcpServer" class="grid gap-4 sm:grid-cols-2">
                <Field>
                  <FieldLabel for="ext-memory-mcp-recall-tool">Recall tool</FieldLabel>
                  <Select :model-value="mcpRecallTool" @update:model-value="(v) => onSelectRecallTool(String(v))">
                    <SelectTrigger id="ext-memory-mcp-recall-tool" class="w-full">
                      <SelectValue placeholder="Choose recall tool" />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectGroup>
                        <SelectItem v-for="t in mcpTools" :key="t.remoteName" :value="t.remoteName">
                          {{ t.remoteName }}
                        </SelectItem>
                      </SelectGroup>
                    </SelectContent>
                  </Select>
                </Field>

                <Field>
                  <FieldLabel for="ext-memory-mcp-recall-arg">Recall query argument</FieldLabel>
                  <Input
                    id="ext-memory-mcp-recall-arg"
                    v-model="mcpRecallQueryArg"
                    placeholder="query"
                    @input="clearFeedback"
                  />
                </Field>

                <Field>
                  <FieldLabel for="ext-memory-mcp-retain-tool">Retain tool (optional)</FieldLabel>
                  <Select :model-value="mcpRetainTool" @update:model-value="(v) => onSelectRetainTool(String(v))">
                    <SelectTrigger id="ext-memory-mcp-retain-tool" class="w-full">
                      <SelectValue placeholder="None (read-only)" />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectGroup>
                        <SelectItem value="__none__">None (read-only recall)</SelectItem>
                        <SelectItem v-for="t in mcpTools" :key="t.remoteName" :value="t.remoteName">
                          {{ t.remoteName }}
                        </SelectItem>
                      </SelectGroup>
                    </SelectContent>
                  </Select>
                </Field>

                <Field v-if="mcpRetainTool !== '__none__'">
                  <FieldLabel for="ext-memory-mcp-retain-arg">Retain text argument</FieldLabel>
                  <Input
                    id="ext-memory-mcp-retain-arg"
                    v-model="mcpRetainTextArg"
                    placeholder="content"
                    @input="clearFeedback"
                  />
                </Field>

                <Field class="sm:col-span-2">
                  <FieldLabel for="ext-memory-mcp-scope-arg">Scope / bank argument (optional)</FieldLabel>
                  <Input
                    id="ext-memory-mcp-scope-arg"
                    v-model="mcpScopeArg"
                    placeholder="Leave blank if the MCP server handles scoping internally (e.g. bank_id, user_id)"
                    @input="clearFeedback"
                  />
                  <FieldDescription>
                    When set, Meshstead passes the resolved per-person/room/agent bank key in this tool argument so private scopes stay isolated.
                  </FieldDescription>
                </Field>
              </div>
            </template>

            <Field>
              <FieldLabel for="ext-memory-prefix">Bank prefix</FieldLabel>
              <Input
                id="ext-memory-prefix"
                v-model="bankPrefix"
                type="text"
                placeholder="Optional namespace prefix"
                @input="clearFeedback"
              />
              <FieldDescription>
                Every bank key automatically includes the organization and scope (private person or room) so memories never mix across people.
              </FieldDescription>
            </Field>

            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="ext-memory-mode">Recall mode</FieldLabel>
                <Select v-model="mode" @update:model-value="clearFeedback">
                  <SelectTrigger id="ext-memory-mode" class="w-full">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem value="Augment">Augment (combine with built-in)</SelectItem>
                      <SelectItem value="ReplaceRecall">Replace recall (fallback on error)</SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
              </Field>

              <Field>
                <FieldLabel for="ext-memory-timeout">Timeout (seconds)</FieldLabel>
                <Input
                  id="ext-memory-timeout"
                  v-model="timeoutSeconds"
                  type="number"
                  min="1"
                  max="30"
                  @input="clearFeedback"
                />
              </Field>
            </div>

            <div class="rounded-lg border p-4 space-y-2">
              <label class="flex items-start gap-3 cursor-pointer">
                <Checkbox
                  id="ext-memory-isolate-agent"
                  class="mt-0.5"
                  :model-value="isolatePrivateByAgent"
                  @update:model-value="(v) => { isolatePrivateByAgent = v === true; clearFeedback() }"
                />
                <span class="space-y-1">
                  <span class="block text-sm font-medium leading-none">Separate private memory banks per agent</span>
                  <span class="block text-xs text-muted-foreground">
                    Give each agent its own isolated private bank per person instead of sharing one private bank across all agents.
                  </span>
                </span>
              </label>
            </div>

            <div class="rounded-lg border p-4 space-y-4">
              <div>
                <h3 class="text-sm font-medium">Bank mappings</h3>
                <p class="text-xs text-muted-foreground">
                  Map a person or shared room to an existing external bank as a read-only legacy source or a primary bank override.
                </p>
              </div>

              <div v-if="bankMappings.length > 0" class="overflow-x-auto">
                <table class="w-full text-sm">
                  <thead>
                    <tr class="border-b text-left text-xs text-muted-foreground">
                      <th class="pb-2 pr-3 font-medium">Scope</th>
                      <th class="pb-2 pr-3 font-medium">Target</th>
                      <th class="pb-2 pr-3 font-medium">Agent</th>
                      <th class="pb-2 pr-3 font-medium">Bank ID</th>
                      <th class="pb-2 pr-3 font-medium">Mode</th>
                      <th class="pb-2 text-right font-medium">Action</th>
                    </tr>
                  </thead>
                  <tbody>
                    <tr v-for="m in bankMappings" :key="m.id" class="border-b last:border-b-0">
                      <td class="py-2 pr-3">{{ targetKindLabel(m.targetKind) }}</td>
                      <td class="py-2 pr-3">{{ targetName(m) }}</td>
                      <td class="py-2 pr-3">{{ agentName(m.agentId) }}</td>
                      <td class="py-2 pr-3 font-mono text-xs">{{ m.bankId }}</td>
                      <td class="py-2 pr-3">
                        <div class="flex flex-wrap items-center gap-1">
                          <Badge :variant="m.readOnly ? 'secondary' : 'default'">
                            {{ m.readOnly ? 'Read-only' : 'Primary' }}
                          </Badge>
                          <Badge v-if="!m.readOnly && m.excludePrivateWrites" variant="outline">
                            No private writes
                          </Badge>
                        </div>
                      </td>
                      <td class="py-2 text-right">
                        <Button
                          type="button"
                          variant="ghost"
                          size="sm"
                          aria-label="Remove bank mapping"
                          @click="removeMapping(m.id)"
                        >
                          <Trash2Icon class="size-4" />
                        </Button>
                      </td>
                    </tr>
                  </tbody>
                </table>
              </div>
              <p v-else class="text-xs text-muted-foreground">No custom bank mappings configured.</p>

              <div class="space-y-3 border-t pt-3">
                <p class="text-xs font-medium text-muted-foreground">Add bank mapping</p>
                <div class="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
                  <Field>
                    <FieldLabel for="ext-mapping-scope">Scope</FieldLabel>
                    <Select v-model="newTargetKind" @update:model-value="clearFeedback">
                      <SelectTrigger id="ext-mapping-scope" class="w-full">
                        <SelectValue />
                      </SelectTrigger>
                      <SelectContent>
                        <SelectGroup>
                          <SelectItem value="private">Private person</SelectItem>
                          <SelectItem value="room">Shared room</SelectItem>
                          <SelectItem value="group">Group</SelectItem>
                          <SelectItem value="org">Organization-wide</SelectItem>
                        </SelectGroup>
                      </SelectContent>
                    </Select>
                  </Field>

                  <Field>
                    <FieldLabel for="ext-mapping-target">{{ newTargetKind === 'private' ? 'Person' : newTargetKind === 'room' ? 'Room' : newTargetKind === 'group' ? 'Group' : 'Organization' }}</FieldLabel>
                    <Select v-model="newTargetId" :disabled="availableTargets.length === 0" @update:model-value="clearFeedback">
                      <SelectTrigger id="ext-mapping-target" class="w-full">
                        <SelectValue :placeholder="availableTargets.length === 0 ? 'None available' : 'Select target'" />
                      </SelectTrigger>
                      <SelectContent>
                        <SelectGroup>
                          <SelectItem v-for="t in availableTargets" :key="t.id" :value="t.id">
                            {{ t.name }}
                          </SelectItem>
                        </SelectGroup>
                      </SelectContent>
                    </Select>
                  </Field>

                  <Field>
                    <FieldLabel for="ext-mapping-agent">Agent</FieldLabel>
                    <Select v-model="newAgentId" @update:model-value="clearFeedback">
                      <SelectTrigger id="ext-mapping-agent" class="w-full">
                        <SelectValue />
                      </SelectTrigger>
                      <SelectContent>
                        <SelectGroup>
                          <SelectItem value="__all__">All agents</SelectItem>
                          <SelectItem v-for="a in agents" :key="a.id" :value="a.id">
                            {{ a.displayName }}
                          </SelectItem>
                        </SelectGroup>
                      </SelectContent>
                    </Select>
                  </Field>

                  <Field>
                    <FieldLabel for="ext-mapping-bank-id">Bank ID</FieldLabel>
                    <Input
                      id="ext-mapping-bank-id"
                      v-model="newBankId"
                      type="text"
                      placeholder="legacy-bank-id"
                      @input="clearFeedback"
                    />
                  </Field>
                </div>

                <div class="flex flex-wrap items-center justify-between gap-3">
                  <div class="flex flex-wrap items-center gap-4">
                    <label class="flex items-center gap-2 text-sm cursor-pointer">
                      <Checkbox
                        id="ext-mapping-readonly"
                        :model-value="newReadOnly"
                        @update:model-value="(v) => { newReadOnly = v === true }"
                      />
                      <span>Read-only legacy bank</span>
                    </label>
                    <label v-if="!newReadOnly" class="flex items-center gap-2 text-sm cursor-pointer">
                      <Checkbox
                        id="ext-mapping-exclude-private"
                        :model-value="newExcludePrivateWrites"
                        @update:model-value="(v) => { newExcludePrivateWrites = v === true }"
                      />
                      <span>Exclude private chat writes</span>
                    </label>
                  </div>

                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    :disabled="!newTargetId || !newBankId.trim()"
                    @click="addMapping"
                  >
                    <PlusIcon class="mr-1.5 size-4" />
                    Add mapping
                  </Button>
                </div>
              </div>
            </div>

            <div class="rounded-lg border p-4 space-y-3">
              <button
                type="button"
                class="flex w-full items-center justify-between text-left text-sm font-medium"
                :aria-expanded="showComputedBanks"
                @click="showComputedBanks = !showComputedBanks"
              >
                <span>Computed bank IDs</span>
                <ChevronDownIcon v-if="showComputedBanks" class="size-4 text-muted-foreground" />
                <ChevronRightIcon v-else class="size-4 text-muted-foreground" />
              </button>

              <div v-if="showComputedBanks" class="space-y-2 border-t pt-3">
                <p v-if="banksQuery.isPending.value" class="text-xs text-muted-foreground">Loading computed bank IDs…</p>
                <p v-else-if="computedBanks.length === 0" class="text-xs text-muted-foreground">No people or shared rooms found.</p>
                <div
                  v-for="b in computedBanks"
                  :key="b.bankId"
                  class="flex items-center justify-between gap-2 rounded-md bg-muted/40 px-3 py-2 text-xs"
                >
                  <div class="min-w-0 space-y-0.5">
                    <div class="font-medium">
                      {{ b.targetKind === 'private' ? 'Private' : b.targetKind === 'agent' ? 'Agent' : 'Room' }}: {{ b.targetName }}
                      <span v-if="b.agentName && b.targetKind !== 'agent'" class="text-muted-foreground"> · {{ b.agentName }}</span>
                    </div>
                    <div class="truncate font-mono text-muted-foreground">{{ b.bankId }}</div>
                  </div>
                  <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    :aria-label="`Copy bank ID ${b.bankId}`"
                    @click="copyBankId(b.bankId)"
                  >
                    <CopyIcon class="mr-1 size-3.5" />
                    {{ copiedBankId === b.bankId ? 'Copied' : 'Copy' }}
                  </Button>
                </div>
              </div>
            </div>
          </template>

          <FieldError v-if="refusal">{{ refusal }}</FieldError>

          <div v-if="testResult" data-testid="ext-memory-test-result" class="flex items-center gap-2 text-sm">
            <Badge :variant="testResult.reachable ? 'default' : 'destructive'">
              {{ testResult.reachable ? 'Reachable' : 'Unreachable' }}
            </Badge>
            <span v-if="testResult.statusCode !== null" class="text-muted-foreground">
              HTTP {{ testResult.statusCode }}
            </span>
            <span class="text-muted-foreground">{{ testResult.latencyMs }} ms</span>
          </div>

          <div class="flex flex-wrap items-center gap-2 pt-2">
            <Button type="submit" :disabled="busy">Save</Button>
            <Button
              v-if="providerKind !== 'None'"
              type="button"
              variant="outline"
              :disabled="busy || testing"
              @click="testConn.mutate()"
            >
              {{ testing ? 'Testing…' : 'Test connection' }}
            </Button>
            <Button
              v-if="view && view.providerKind !== 'None'"
              type="button"
              variant="ghost"
              :disabled="busy"
              @click="remove.mutate()"
            >
              Remove
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
