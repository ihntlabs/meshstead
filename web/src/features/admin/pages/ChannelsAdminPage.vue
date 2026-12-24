<script setup lang="ts">
import { Plus } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import ChannelRailLayout, { type ChannelRailItem } from '@/features/settings/components/ChannelRailLayout.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/shared/ui/dropdown-menu'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  createAdminChannelBridge,
  deleteAdminChannelBridge,
  getAdminDiscordChannel,
  getAdminSlackChannel,
  getAdminTelegramChannel,
  listAdminChannelBridges,
  listAgents,
  rotateAdminChannelBridgeSecret,
  testAdminChannelBridge,
  updateAdminChannelBridge,
  type ChannelBridgeAdminView,
  type ChannelBridgePreset,
  type ChannelBridgeTestResult,
  type CreateChannelBridgeInput,
} from '../api'
import AdminPage from '../components/AdminPage.vue'
import BotChannelRailPanel from '../components/BotChannelRailPanel.vue'
import ChannelBridgeDialog from '../components/ChannelBridgeDialog.vue'
import ChannelBridgePanel from '../components/ChannelBridgePanel.vue'
import { CHANNEL_BRIDGE_PRESETS } from '../components/channelBridgePresets'

const route = useRoute()
const router = useRouter()
const queryClient = useQueryClient()

const telegramQuery = useQuery({ queryKey: keys.channels.adminTelegram(), queryFn: getAdminTelegramChannel })
const discordQuery = useQuery({ queryKey: keys.channels.adminDiscord(), queryFn: getAdminDiscordChannel })
const slackQuery = useQuery({ queryKey: keys.channels.adminSlack(), queryFn: getAdminSlackChannel })
const bridgesQuery = useQuery({ queryKey: keys.channels.adminBridges(), queryFn: listAdminChannelBridges })
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })

const telegramRaw = computed(() => telegramQuery.data.value)
const discordRaw = computed(() => discordQuery.data.value)
const slackRaw = computed(() => slackQuery.data.value)
const bridges = computed(() => bridgesQuery.data.value ?? [])

const error = shallowRef<string | null>(null)
const dialogOpen = shallowRef(false)
const dialogPreset = shallowRef<ChannelBridgePreset>('matrix')
const editingBridge = shallowRef<ChannelBridgeAdminView | null>(null)
const dialogError = shallowRef<string | null>(null)
const revealedSecret = shallowRef<{ slug: string; secret: string } | null>(null)
const testResults = shallowRef<Record<string, ChannelBridgeTestResult>>({})

const railItems = computed<ChannelRailItem[]>(() => {
  const tg = telegramRaw.value
  const dc = discordRaw.value
  const sl = slackRaw.value
  const slHasTokens = Boolean(sl?.botTokenSet && sl?.appTokenSet)
  const builtIns: ChannelRailItem[] = [
    {
      id: 'telegram',
      label: 'Telegram',
      statusLabel: tg?.enabled ? 'Connected' : tg?.tokenSet ? 'Paused' : 'Not set up',
      tone: tg?.enabled ? 'active' : tg?.tokenSet ? 'paused' : 'muted',
      priority: tg?.enabled ? 6 : tg?.tokenSet ? 3 : 2,
    },
    {
      id: 'discord',
      label: 'Discord',
      statusLabel: dc?.enabled ? 'Connected' : dc?.tokenSet ? 'Paused' : 'Not set up',
      tone: dc?.enabled ? 'active' : dc?.tokenSet ? 'paused' : 'muted',
      priority: dc?.enabled ? 5 : dc?.tokenSet ? 2 : 1,
    },
    {
      id: 'slack',
      label: 'Slack',
      statusLabel: sl?.enabled ? 'Connected' : slHasTokens ? 'Paused' : 'Not set up',
      tone: sl?.enabled ? 'active' : slHasTokens ? 'paused' : 'muted',
      priority: sl?.enabled ? 4 : slHasTokens ? 2 : 0,
    },
  ]
  const bridgeItems: ChannelRailItem[] = bridges.value.map((b) => ({
    id: b.channelId,
    label: b.displayName,
    statusLabel: b.enabled ? 'Enabled' : 'Paused',
    tone: b.enabled ? 'active' : 'paused',
    priority: b.enabled ? 3 : 1,
  }))
  return [...builtIns, ...bridgeItems]
})

const selectedChannelId = computed({
  get() {
    const q = typeof route.query.channel === 'string' ? route.query.channel : ''
    if (q && railItems.value.some((i) => i.id === q)) return q
    const sorted = railItems.value.toSorted((a, b) => (b.priority ?? 0) - (a.priority ?? 0))
    return sorted[0]?.id ?? 'telegram'
  },
  set(id: string) {
    void router.replace({ query: { ...route.query, channel: id } })
  },
})

const selectedBridge = computed(() =>
  selectedChannelId.value.startsWith('bridge:')
    ? bridges.value.find((b) => b.channelId === selectedChannelId.value) ?? null
    : null,
)

const agentNameById = computed(() => {
  const map = new Map<string, string>()
  for (const agent of agentsQuery.data.value ?? [])
    map.set(agent.id, agent.displayName)
  return map
})

const invalidateChannels = () => queryClient.invalidateQueries({ queryKey: keys.channels.root() })

const createBridgeMutation = useMutation({
  mutationFn: async (input: CreateChannelBridgeInput) => {
    dialogError.value = null
    const res = await createAdminChannelBridge(input)
    return res
  },
  onSuccess: async (res) => {
    dialogOpen.value = false
    revealedSecret.value = { slug: res.bridge.slug, secret: res.signingSecret }
    toast.success(`Added ${res.bridge.displayName} bridge.`)
    await invalidateChannels()
    selectedChannelId.value = res.bridge.channelId
  },
  onError: (e) => {
    dialogError.value = e instanceof ApiError ? e.message : 'Could not create channel bridge.'
  },
})

const updateBridgeMutation = useMutation({
  mutationFn: async ({ slug, input }: { slug: string; input: CreateChannelBridgeInput }) => {
    dialogError.value = null
    const { slug: _ignored, ...updateBody } = input
    return updateAdminChannelBridge(slug, updateBody)
  },
  onSuccess: async (bridge) => {
    dialogOpen.value = false
    toast.success(`Updated ${bridge.displayName} bridge.`)
    await invalidateChannels()
  },
  onError: (e) => {
    dialogError.value = e instanceof ApiError ? e.message : 'Could not update channel bridge.'
  },
})

const deleteBridgeMutation = useMutation({
  mutationFn: async (bridge: ChannelBridgeAdminView) => {
    error.value = null
    await deleteAdminChannelBridge(bridge.slug)
    return bridge
  },
  onSuccess: async (bridge) => {
    if (revealedSecret.value?.slug === bridge.slug) revealedSecret.value = null
    const nextResults = { ...testResults.value }
    delete nextResults[bridge.slug]
    testResults.value = nextResults
    toast.success(`Removed ${bridge.displayName} bridge.`)
    await invalidateChannels()
    selectedChannelId.value = 'telegram'
  },
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not remove channel bridge.'
  },
})

const rotateSecretMutation = useMutation({
  mutationFn: async (bridge: ChannelBridgeAdminView) => {
    error.value = null
    return rotateAdminChannelBridgeSecret(bridge.slug)
  },
  onSuccess: async (res) => {
    revealedSecret.value = { slug: res.bridge.slug, secret: res.signingSecret }
    toast.success(`Rotated signing secret for ${res.bridge.displayName}.`)
    await invalidateChannels()
  },
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not rotate signing secret.'
  },
})

const testBridgeMutation = useMutation({
  mutationFn: async (bridge: ChannelBridgeAdminView) => {
    error.value = null
    const result = await testAdminChannelBridge(bridge.slug)
    return { bridge, result }
  },
  onSuccess: ({ bridge, result }) => {
    testResults.value = { ...testResults.value, [bridge.slug]: result }
    if (result.ok) {
      toast.success(`${bridge.displayName} bridge ping succeeded (${result.latencyMs}ms).`)
    } else {
      toast.error(result.error ?? `${bridge.displayName} bridge ping failed.`)
    }
  },
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not test channel bridge.'
  },
})

const bridgeBusy = computed(
  () => createBridgeMutation.isPending.value
    || updateBridgeMutation.isPending.value
    || deleteBridgeMutation.isPending.value
    || rotateSecretMutation.isPending.value
    || testBridgeMutation.isPending.value,
)

function openAddBridge(preset: ChannelBridgePreset) {
  editingBridge.value = null
  dialogPreset.value = preset
  dialogError.value = null
  dialogOpen.value = true
}

function openEditBridge(bridge: ChannelBridgeAdminView) {
  editingBridge.value = bridge
  dialogPreset.value = bridge.preset
  dialogError.value = null
  dialogOpen.value = true
}

function submitBridgeDialog(payload: CreateChannelBridgeInput) {
  if (editingBridge.value) {
    updateBridgeMutation.mutate({ slug: editingBridge.value.slug, input: payload })
  } else {
    createBridgeMutation.mutate(payload)
  }
}

const loadError = computed(() => {
  const e = telegramQuery.error.value ?? discordQuery.error.value ?? slackQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Channel settings could not be loaded.'
})

const hasAnyChannelData = computed(() => Boolean(telegramRaw.value || discordRaw.value || slackRaw.value || bridges.value.length > 0))
const initialLoading = computed(() =>
  telegramQuery.isPending.value && discordQuery.isPending.value && slackQuery.isPending.value && bridgesQuery.isPending.value,
)
</script>

<template>
  <AdminPage
    wide
    title="Channels"
    description="Connect messaging channels so people in your organization can chat with agents and handle notifications outside the browser."
  >
    <div class="flex flex-wrap items-center justify-end gap-2">
      <DropdownMenu>
        <DropdownMenuTrigger as-child>
          <Button type="button" size="sm" variant="outline" data-add-bridge class="pointer-coarse:min-h-11">
            <Plus class="size-4" />
            <span>Add bridge</span>
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end" class="w-56">
          <DropdownMenuItem
            v-for="preset in CHANNEL_BRIDGE_PRESETS"
            :key="preset.id"
            :data-add-bridge-preset="preset.id"
            class="pointer-coarse:min-h-11"
            @select="openAddBridge(preset.id)"
          >
            {{ preset.label }}
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
    </div>

    <p v-if="loadError || error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ error ?? loadError }}
    </p>

    <div
      v-if="bridgesQuery.isError.value"
      data-bridges-error
      role="alert"
      class="flex flex-wrap items-center justify-between gap-2 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm text-destructive"
    >
      <span>Could not load custom channel bridges.</span>
      <Button type="button" size="sm" variant="outline" class="pointer-coarse:min-h-11" @click="bridgesQuery.refetch()">
        Retry
      </Button>
    </div>

    <div v-if="initialLoading" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading channel settings">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${100 - n * 18}%` }" />
    </div>

    <ChannelRailLayout v-else-if="hasAnyChannelData" v-model="selectedChannelId" :items="railItems">
      <BotChannelRailPanel
        v-if="selectedChannelId === 'telegram' || selectedChannelId === 'discord' || selectedChannelId === 'slack'"
        :channel="selectedChannelId"
        :telegram-raw="telegramRaw"
        :discord-raw="discordRaw"
        :slack-raw="slackRaw"
        :agent-name-by-id="agentNameById"
        @error="(msg) => { error = msg }"
      />

      <ChannelBridgePanel
        v-else-if="selectedBridge"
        :bridge="selectedBridge"
        :revealed-secret="revealedSecret?.slug === selectedBridge.slug ? revealedSecret.secret : null"
        :test-result="testResults[selectedBridge.slug] ?? null"
        :busy="bridgeBusy"
        :testing="testBridgeMutation.isPending.value"
        :rotating="rotateSecretMutation.isPending.value"
        :removing="deleteBridgeMutation.isPending.value"
        @edit="openEditBridge(selectedBridge)"
        @test="testBridgeMutation.mutate(selectedBridge)"
        @rotate-secret="rotateSecretMutation.mutate(selectedBridge)"
        @remove="deleteBridgeMutation.mutate(selectedBridge)"
        @dismiss-secret="revealedSecret = null"
      />
    </ChannelRailLayout>

    <ChannelBridgeDialog
      v-model:open="dialogOpen"
      :editing="editingBridge"
      :initial-preset="dialogPreset"
      :busy="createBridgeMutation.isPending.value || updateBridgeMutation.isPending.value"
      :form-error="dialogError"
      @submit="submitBridgeDialog"
    />
  </AdminPage>
</template>
