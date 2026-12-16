<script setup lang="ts">
import { AlertCircle, Check, Copy, KeyRound, Plus, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { useClipboard } from '@vueuse/core'
import { computed, ref, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { api, ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Alert, AlertDescription, AlertTitle } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { createApiKey, listApiKeys, revokeApiKey, type ApiKeyCreated } from '../apiKeysApi'

type AgentOption = { id: string; displayName: string }

const queryClient = useQueryClient()

const keysQuery = useQuery({
  queryKey: keys.apiKeys.mine(),
  queryFn: listApiKeys,
})

const agentsQuery = useQuery({
  queryKey: keys.agents.all(),
  queryFn: () => api<AgentOption[]>('/api/agents'),
})

const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')

const apiKeys = computed(() => keysQuery.data.value ?? [])
const agents = computed(() => agentsQuery.data.value ?? [])
const agentNameById = computed(() => new Map(agents.value.map((a) => [a.id, a.displayName])))
const loadError = computed(() => {
  const e = keysQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Your API keys could not be loaded.'
})

function agentDisplayName(id: string) {
  return agentNameById.value.get(id) ?? id
}

const NO_AGENT = '__none__'
const name = ref('')
const defaultAgentId = ref('')
const selectedAgentId = computed({
  get: () => defaultAgentId.value || NO_AGENT,
  set: (v: string) => {
    defaultAgentId.value = v === NO_AGENT ? '' : v
  },
})
const allowAdmin = ref(false)
const createdKey = ref<ApiKeyCreated | null>(null)
const { copy, copied } = useClipboard({ copiedDuring: 2000, legacy: true })
const formError = ref<string | null>(null)

const create = useMutation({
  mutationFn: () =>
    createApiKey({
      name: name.value,
      defaultAgentId: defaultAgentId.value || null,
      allowAdmin: isAdmin.value ? allowAdmin.value : false,
    }),
  onSuccess: async (created) => {
    formError.value = null
    createdKey.value = created
    name.value = ''
    defaultAgentId.value = ''
    allowAdmin.value = false
    toast.success(`Created API key "${created.name}".`)
    await queryClient.invalidateQueries({ queryKey: keys.apiKeys.root() })
  },
  onError: (err) => {
    formError.value = err instanceof ApiError ? err.message : 'Could not create API key.'
  },
})

const confirmingRevokeKey = shallowRef<{ id: string; name: string } | null>(null)

const revoke = useMutation({
  mutationFn: (id: string) => revokeApiKey(id),
  onSuccess: async (_res, id) => {
    confirmingRevokeKey.value = null
    if (createdKey.value?.id === id) createdKey.value = null
    toast.success('API key revoked.')
    await queryClient.invalidateQueries({ queryKey: keys.apiKeys.root() })
  },
  onError: (err) => {
    toast.error(err instanceof ApiError ? err.message : 'Could not revoke API key.')
  },
})

function submit() {
  if (!name.value.trim()) {
    formError.value = 'Enter a name for this API key.'
    return
  }
  formError.value = null
  create.mutate()
}

async function copyCreatedKey() {
  if (!createdKey.value) return
  try {
    await copy(createdKey.value.key)
    toast.success('Copied API key to clipboard.')
  } catch {
    toast.error('Could not copy to clipboard.')
  }
}

function formatDate(iso: string | null) {
  if (!iso) return 'Never'
  return new Date(iso).toLocaleDateString(undefined, {
    year: 'numeric',
    month: 'short',
    day: 'numeric',
  })
}
</script>

<template>
  <div class="space-y-6">
    <Card>
      <CardHeader>
        <CardTitle>Personal API keys</CardTitle>
        <CardDescription>
          Use personal bearer keys (<code class="font-mono text-xs">msk_...</code>) with the OpenAI-compatible
          <code class="font-mono text-xs">/v1/models</code>, <code class="font-mono text-xs">/v1/chat/completions</code>,
          and <code class="font-mono text-xs">/v1/responses</code> endpoints.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <form class="flex flex-col gap-3" @submit.prevent="submit">
          <div class="flex flex-col gap-3 sm:flex-row sm:items-end">
            <div class="flex-1 space-y-1.5">
              <Label for="api-key-name">Key name</Label>
              <Input
                id="api-key-name"
                v-model="name"
                placeholder="e.g. Local script, CLI tool"
                maxlength="100"
                :disabled="create.isPending.value"
              />
            </div>
            <div class="w-full space-y-1.5 sm:w-52">
              <Label for="api-key-agent">Default agent (optional)</Label>
              <Select v-model="selectedAgentId" :disabled="create.isPending.value">
                <SelectTrigger id="api-key-agent" class="w-full">
                  <SelectValue placeholder="None" />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem :value="NO_AGENT">None</SelectItem>
                  <SelectItem v-for="a in agents" :key="a.id" :value="a.id">
                    {{ a.displayName }} ({{ a.id }})
                  </SelectItem>
                </SelectContent>
              </Select>
            </div>
            <Button type="submit" :disabled="create.isPending.value">
              <Plus class="mr-1.5 size-4" />
              Create API key
            </Button>
          </div>
          <div v-if="isAdmin" class="flex items-center gap-2 text-sm text-muted-foreground">
            <Checkbox
              id="api-key-allow-admin"
              :model-value="allowAdmin"
              :disabled="create.isPending.value"
              @update:model-value="(v) => { allowAdmin = v === true }"
            />
            <Label for="api-key-allow-admin" class="cursor-pointer font-normal text-muted-foreground">
              Allow admin endpoints (<code class="font-mono text-xs">/api/admin/*</code>); off by default
            </Label>
          </div>
        </form>
        <p v-if="formError" class="mt-2 text-sm text-destructive">
          {{ formError }}
        </p>
      </CardContent>
    </Card>

    <Card v-if="createdKey" class="border-primary/40 bg-primary/5">
      <CardHeader>
        <CardTitle class="text-base">Copy your new API key</CardTitle>
        <CardDescription>
          This is the only time the full key for <strong>{{ createdKey.name }}</strong> will be shown.
        </CardDescription>
      </CardHeader>
      <CardContent class="flex flex-col gap-3 sm:flex-row sm:items-center">
        <code
          data-testid="created-api-key-value"
          class="flex-1 overflow-x-auto rounded-md border bg-background px-3 py-2 font-mono text-xs select-all"
        >
          {{ createdKey.key }}
        </code>
        <div class="flex items-center gap-2">
          <Button type="button" variant="secondary" size="sm" @click="copyCreatedKey">
            <Check v-if="copied" class="mr-1.5 size-4" />
            <Copy v-else class="mr-1.5 size-4" />
            {{ copied ? 'Copied' : 'Copy' }}
          </Button>
          <Button type="button" variant="ghost" size="sm" @click="createdKey = null">
            Dismiss
          </Button>
        </div>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle>Active keys</CardTitle>
        <CardDescription>Revoking a key immediately blocks any client using it.</CardDescription>
      </CardHeader>
      <CardContent>
        <div v-if="keysQuery.isLoading.value" class="space-y-3">
          <Skeleton class="h-12 w-full" />
          <Skeleton class="h-12 w-full" />
        </div>

        <Alert v-else-if="keysQuery.isError.value" variant="destructive" data-api-keys-error>
          <AlertCircle class="size-4" />
          <AlertTitle>Could not load API keys</AlertTitle>
          <AlertDescription>{{ loadError }}</AlertDescription>
        </Alert>

        <Empty v-else-if="apiKeys.length === 0">
          <EmptyHeader>
            <EmptyMedia variant="icon">
              <KeyRound />
            </EmptyMedia>
            <EmptyTitle>No API keys yet</EmptyTitle>
            <EmptyDescription>Create a personal API key above to call Meshstead from external tools.</EmptyDescription>
          </EmptyHeader>
        </Empty>

        <ul v-else class="divide-y">
          <li
            v-for="k in apiKeys"
            :key="k.id"
            class="flex flex-col gap-2 py-3 first:pt-0 last:pb-0 sm:flex-row sm:items-center sm:justify-between"
          >
            <div class="space-y-1">
              <div class="flex flex-wrap items-center gap-2">
                <span class="font-medium">{{ k.name }}</span>
                <Badge variant="secondary" class="font-mono text-xs">{{ k.keyPrefix }}…</Badge>
                <Badge variant="outline" class="text-xs">Chat</Badge>
                <Badge v-if="k.scopes?.includes('admin')" variant="destructive" class="text-xs">
                  Admin
                </Badge>
                <Badge v-if="k.defaultAgentId" variant="outline" class="text-xs" data-api-key-agent>
                  Agent: {{ agentDisplayName(k.defaultAgentId) }}
                </Badge>
              </div>
              <p class="text-xs text-muted-foreground">
                Created {{ formatDate(k.createdAt) }} · Last used: {{ formatDate(k.lastUsedAt) }}
              </p>
            </div>
            <Button
              type="button"
              variant="ghost"
              size="sm"
              class="text-destructive hover:text-destructive"
              :disabled="revoke.isPending.value"
              data-revoke-api-key
              @click="confirmingRevokeKey = { id: k.id, name: k.name }"
            >
              <Trash2 class="mr-1.5 size-4" />
              Revoke
            </Button>
          </li>
        </ul>
      </CardContent>
    </Card>

    <ConfirmDialog
      :open="confirmingRevokeKey !== null"
      :title="`Revoke ${confirmingRevokeKey?.name ?? 'API key'}?`"
      description="Any integrations or scripts using this key will immediately lose access."
      confirm-label="Revoke key"
      confirming-label="Revoking…"
      confirm-test-id="confirm-revoke-api-key"
      :busy="revoke.isPending.value"
      @update:open="(open) => { if (!open) confirmingRevokeKey = null }"
      @confirm="confirmingRevokeKey && revoke.mutate(confirmingRevokeKey.id)"
    />
  </div>
</template>
