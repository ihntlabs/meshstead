<script setup lang="ts">
import { Bot, Send, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import ChannelRailLayout, { type ChannelRailItem } from '@/features/settings/components/ChannelRailLayout.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  deleteAdminAgentTelegramChannel,
  deleteAdminTelegramChannel,
  getAdminTelegramChannel,
  listAgents,
  saveAdminAgentTelegramChannel,
  saveAdminTelegramChannel,
} from '../api'
import AdminPage from '../components/AdminPage.vue'

const route = useRoute()
const router = useRouter()
const queryClient = useQueryClient()
const telegramQuery = useQuery({ queryKey: keys.channels.adminTelegram(), queryFn: getAdminTelegramChannel })
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const status = computed(() => telegramQuery.data.value)

const railItems = computed<ChannelRailItem[]>(() => {
  const s = status.value
  const statusLabel = s?.enabled ? 'Connected' : s?.tokenSet ? 'Paused' : 'Not set up'
  const tone: ChannelRailItem['tone'] = s?.enabled ? 'active' : s?.tokenSet ? 'paused' : 'muted'
  const priority = s?.enabled ? 2 : s?.tokenSet ? 1 : 0
  return [{
    id: 'telegram',
    label: 'Telegram',
    statusLabel,
    tone,
    priority,
  }]
})

const selectedChannelId = computed({
  get() {
    const q = typeof route.query.channel === 'string' ? route.query.channel : ''
    if (q && railItems.value.some((i) => i.id === q)) return q
    return railItems.value[0]?.id ?? 'telegram'
  },
  set(id: string) {
    void router.replace({ query: { ...route.query, channel: id } })
  },
})

const botToken = ref('')
const agentTokens = reactive<Record<string, string>>({})
const error = ref<string | null>(null)

const agentNameById = computed(() => {
  const map = new Map<string, string>()
  for (const agent of agentsQuery.data.value ?? [])
    map.set(agent.id, agent.displayName)
  return map
})

const statusBadge = computed(() => {
  if (!status.value) return null
  if (status.value.enabled && status.value.botHandle) return `Connected · @${status.value.botHandle}`
  if (status.value.enabled) return 'Enabled'
  if (status.value.tokenSet) return 'Paused'
  return 'Not set up'
})

const saveMutation = useMutation({
  mutationFn: async (enabled: boolean) => {
    error.value = null
    const trimmed = botToken.value.trim()
    await saveAdminTelegramChannel({
      enabled,
      botToken: trimmed.length > 0 ? trimmed : null,
    })
    botToken.value = ''
    toast.success(enabled ? 'Telegram bot saved and enabled.' : 'Telegram bot paused.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not save Telegram bot settings.'
  },
})

const removeMutation = useMutation({
  mutationFn: async () => {
    error.value = null
    await deleteAdminTelegramChannel()
    botToken.value = ''
    toast.success('Telegram bot configuration removed.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not remove Telegram bot configuration.'
  },
})

const saveAgentBotMutation = useMutation({
  mutationFn: async ({ agentId, enabled }: { agentId: string; enabled: boolean }) => {
    error.value = null
    const trimmed = (agentTokens[agentId] ?? '').trim()
    await saveAdminAgentTelegramChannel(agentId, {
      enabled,
      botToken: trimmed.length > 0 ? trimmed : null,
    })
    agentTokens[agentId] = ''
    const label = agentNameById.value.get(agentId) ?? agentId
    toast.success(enabled ? `Telegram bot saved for ${label}.` : `Telegram bot paused for ${label}.`)
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not save agent bot settings.'
  },
})

const removeAgentBotMutation = useMutation({
  mutationFn: async (agentId: string) => {
    error.value = null
    await deleteAdminAgentTelegramChannel(agentId)
    agentTokens[agentId] = ''
    toast.success('Dedicated agent bot removed.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not remove agent bot.'
  },
})

const busy = computed(
  () => saveMutation.isPending.value
    || removeMutation.isPending.value
    || saveAgentBotMutation.isPending.value
    || removeAgentBotMutation.isPending.value,
)

const loadError = computed(() => {
  const e = telegramQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Channel settings could not be loaded.'
})
</script>

<template>
  <AdminPage
    wide
    title="Channels"
    description="Connect messaging channels so people in your organization can chat with agents and handle notifications outside the browser."
  >
    <p v-if="loadError || error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ error ?? loadError }}
    </p>

    <div v-if="telegramQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading channel settings">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${100 - n * 18}%` }" />
    </div>

    <ChannelRailLayout v-else-if="status" v-model="selectedChannelId" :items="railItems">
      <div v-if="selectedChannelId === 'telegram'" class="flex flex-col gap-6">
      <Card data-telegram-admin>
        <CardHeader>
          <div class="flex flex-wrap items-center justify-between gap-2">
            <CardTitle class="flex items-center gap-2">
              <Send class="size-4" />
              <span>Telegram bot (Organization)</span>
            </CardTitle>
            <div class="flex flex-wrap items-center gap-2">
              <Badge v-if="status.threadedMode" data-telegram-threaded variant="secondary">Threaded Mode</Badge>
              <Badge v-if="statusBadge" data-telegram-status :variant="status.enabled ? 'default' : 'secondary'">
                {{ statusBadge }}
              </Badge>
            </div>
          </div>
          <CardDescription>
            Create a bot with <span class="font-mono">@BotFather</span> on Telegram (<span class="font-mono">/newbot</span>), paste the bot token below, and people can link their own Telegram accounts under Settings → Channels.
          </CardDescription>
        </CardHeader>
        <CardContent class="flex flex-col gap-4">
          <form class="flex flex-col gap-3" @submit.prevent="saveMutation.mutate(true)">
            <div class="flex flex-col gap-1.5">
              <Label for="telegram-bot-token">Bot token</Label>
              <Input
                id="telegram-bot-token"
                v-model="botToken"
                type="password"
                autocomplete="off"
                :placeholder="status.tokenSet ? `Saved (••••${status.tokenLast4 ?? ''}) — enter a new token to replace` : '123456789:AAH...'"
                :disabled="busy"
              />
            </div>

            <p class="text-xs text-muted-foreground" data-linked-count>
              Linked people: {{ status.linkedCount }}
              <span v-if="status.enabled"> · Polling {{ status.running ? 'active' : 'starting' }}</span>
            </p>

            <p v-if="status.tokenSet && !status.threadedMode" class="rounded-xl border bg-muted/40 px-3 py-2 text-xs text-muted-foreground">
              Tip: Enable <span class="font-semibold">Threaded Mode</span> in <span class="font-mono">@BotFather</span> (<span class="font-mono">Bot Settings → Threaded Mode</span>) and re-save so Telegram opens each agent and shared room in its own tab automatically.
            </p>

            <div class="flex flex-wrap gap-2">
              <Button
                data-telegram-enable
                type="submit"
                :disabled="busy || (!status.tokenSet && !botToken.trim())"
              >
                {{ status.enabled ? 'Save changes' : 'Enable & Save' }}
              </Button>

              <Button
                v-if="status.enabled"
                data-telegram-pause
                type="button"
                variant="outline"
                :disabled="busy"
                @click="saveMutation.mutate(false)"
              >
                Pause
              </Button>

              <Button
                v-if="status.tokenSet"
                data-telegram-remove
                type="button"
                variant="outline"
                :disabled="busy"
                @click="removeMutation.mutate()"
              >
                <Trash2 class="size-3.5" />
                <span>Remove</span>
              </Button>
            </div>
          </form>
        </CardContent>
      </Card>

      <Card v-if="status.agentBots.length > 0" data-agent-bots>
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <Bot class="size-4" />
            <span>Dedicated agent bots (Optional)</span>
          </CardTitle>
          <CardDescription>
            Give individual agents their own standalone Telegram bot handle. Linked users can tap Open and chat with that agent immediately without re-linking.
          </CardDescription>
        </CardHeader>
        <CardContent class="flex flex-col gap-4">
          <div
            v-for="slot in status.agentBots"
            :key="slot.agentId"
            :data-agent-bot="slot.agentId"
            class="flex flex-col gap-3 rounded-xl border p-3.5"
          >
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div>
                <p class="font-medium">{{ agentNameById.get(slot.agentId) ?? slot.agentId }}</p>
                <p v-if="slot.botHandle" class="text-xs text-muted-foreground">@{{ slot.botHandle }}</p>
              </div>
              <Badge :data-agent-bot-status="slot.agentId" :variant="slot.enabled ? 'default' : 'secondary'">
                {{ slot.enabled && slot.botHandle ? `Connected · @${slot.botHandle}` : slot.tokenSet ? 'Paused' : 'Optional' }}
              </Badge>
            </div>

            <form class="flex flex-wrap items-end gap-2" @submit.prevent="saveAgentBotMutation.mutate({ agentId: slot.agentId, enabled: true })">
              <div class="min-w-52 flex-1">
                <Label :for="`agent-bot-${slot.agentId}`" class="sr-only">Bot token for {{ agentNameById.get(slot.agentId) ?? slot.agentId }}</Label>
                <Input
                  :id="`agent-bot-${slot.agentId}`"
                  v-model="agentTokens[slot.agentId]"
                  :data-agent-token="slot.agentId"
                  type="password"
                  autocomplete="off"
                  :placeholder="slot.tokenSet ? `Saved (••••${slot.tokenLast4 ?? ''}) — enter token to replace` : '123456789:AAH...'"
                  :disabled="busy"
                />
              </div>

              <Button
                :data-agent-save="slot.agentId"
                type="submit"
                size="sm"
                :disabled="busy || (!slot.tokenSet && !(agentTokens[slot.agentId] ?? '').trim())"
              >
                {{ slot.enabled ? 'Save' : 'Enable' }}
              </Button>

              <Button
                v-if="slot.enabled"
                :data-agent-pause="slot.agentId"
                type="button"
                variant="outline"
                size="sm"
                :disabled="busy"
                @click="saveAgentBotMutation.mutate({ agentId: slot.agentId, enabled: false })"
              >
                Pause
              </Button>

              <Button
                v-if="slot.tokenSet"
                :data-agent-remove="slot.agentId"
                type="button"
                variant="outline"
                size="sm"
                :disabled="busy"
                @click="removeAgentBotMutation.mutate(slot.agentId)"
              >
                Remove
              </Button>
            </form>
          </div>
        </CardContent>
      </Card>
      </div>
    </ChannelRailLayout>
  </AdminPage>
</template>
